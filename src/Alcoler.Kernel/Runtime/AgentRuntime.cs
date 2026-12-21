using System.Collections.Concurrent;
using Alcoler.Contracts.Commands;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Storage;
using Alcoler.Contracts.Subagents;
using Alcoler.Contracts.Tools;
using Alcoler.Contracts.Workspace;
using Alcoler.Kernel.Prompts;
using Alcoler.Kernel.Subagents;
using Alcoler.Kernel.Tools;
using Alcoler.Kernel.Workflows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Alcoler.Kernel.Runtime;

public sealed record AgentRuntimeOptions
{
    public required ISessionStore Store { get; init; }

    public bool OwnsStore { get; init; }

    public required IArtifactStore Artifacts { get; init; }

    public required IReadOnlyList<IModelProvider> Providers { get; init; }

    public required IReadOnlyList<ITool> Tools { get; init; }

    public Func<CancellationToken, ValueTask<IReadOnlyList<ITool>>>? SessionToolsProvider { get; init; }

    public required Func<string, IToolWorkspace> WorkspaceFactory { get; init; }

    public PermissionRuleset PermissionRules { get; init; } = PermissionRuleset.Empty;

    public ModelSelection? DefaultModel { get; init; }

    public string? AgentInstructions { get; init; }

    public string? CustomSystemPrompt { get; init; }

    public bool SessionTitleGenerationEnabled { get; init; }

    public TimeSpan SessionTitleGenerationTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan InteractionTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public string? ShellName { get; init; }

    public string? SubagentOutputRoot { get; init; }

    public string? ToolOutputRoot { get; init; }

    public Func<ShellEnvironment?, ShellEnvironment>? ResolveShell { get; init; }

    internal Func<ShellEnvironment?, string>? CustomSystemPromptFactory { get; init; }

    public Func<string, GitSnapshot?>? GitSnapshotProvider { get; init; }

    public string? SkillsListing { get; init; }

    public string? UserSkillsBase { get; init; }

    public string? UserDataDirectory { get; init; }

    public Func<IReadOnlyList<string>>? DisabledSkillPathsProvider { get; init; }

    public ITodoStore? TodoStore { get; init; }

    public IPlanFileStore PlanFileStore { get; init; } = NullPlanFileStore.Instance;

    public WorkflowRegistry Workflows { get; init; } = WorkflowRegistry.BuiltIn;

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public ILoggerFactory? Logging { get; init; }
}

public sealed partial class AgentRuntime : IAgentRuntime, ISessionActivityRuntime
{
    private readonly AgentRuntimeOptions _options;
    private readonly ConcurrentDictionary<SessionId, SessionRuntime> _sessions = new();
    private readonly ConcurrentDictionary<SessionId, IDisposable> _sessionOwners = new();
    private readonly object _resumeSync = new();
    private readonly Dictionary<SessionId, ResumeGate> _resumeGates = [];
    private readonly ConcurrentDictionary<(SessionId Parent, SessionId Child), SubagentActivitySubscription> _subagentRuntimes = new();
    private readonly ConcurrentDictionary<SubagentMessenger, byte> _subagentMessengers = new();
    private readonly ToolRegistry _tools;
    private readonly ConcurrentDictionary<(long Generation, string ProviderId, string ModelId), IChatModel> _modelCache = new();
    private readonly ILoggerFactory _logging;
    private IReadOnlyList<IModelProvider> _providers;
    private ModelSelection? _defaultModel;
    private long _providerGeneration;
    private bool _disposed;

    private sealed class ResumeGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int Users { get; set; }
    }

    public AgentRuntime(AgentRuntimeOptions options)
    {
        _options = options;
        _tools = new ToolRegistry(options.Tools);
        _providers = options.Providers;
        _defaultModel = options.DefaultModel;
        _logging = options.Logging ?? NullLoggerFactory.Instance;
    }

    public async ValueTask<SessionHandle> CreateSessionAsync(SessionOptions options, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (!_options.Workflows.TryNormalize(options.ActiveWorkflows, out var activeWorkflows, out var workflowError))
        {
            throw new InvalidOperationException(workflowError);
        }
        var now = _options.Clock.GetUtcNow();
        var title = options.Title ?? "New session";
        var selection = options.ModelSelection ?? Volatile.Read(ref _defaultModel);
        var record = new SessionRecord(
            StrongId.NewSessionId(),
            options.WorkspaceRoot,
            title,
            options.PermissionMode,
            selection,
            now,
            now,
            ParentSessionId: options.ParentSessionId,
            TitleSource: options.Title is null ? SessionTitleSource.Default : SessionTitleSource.Custom,
            Shell: options.Shell,
            ActiveWorkflows: activeWorkflows.Count == 0 ? null : activeWorkflows,
            PlanEnabled: options.PlanEnabled);
        using var owner = new PendingOwnership(_options.Store.AcquireSessionLease(record.Id));
        await _options.Store.UpsertSessionAsync(record, cancellationToken).ConfigureAwait(false);
        await CreateRuntimeAsync(record, owner, isNewSession: true, cancellationToken).ConfigureAwait(false);
        SessionListChanged?.Invoke();
        return new SessionHandle(record.Id, record.WorkspaceRoot, record.Title);
    }

    public async ValueTask<SessionHandle?> GetSessionHandleAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        var record = await _options.Store.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return record is null ? null : new SessionHandle(record.Id, record.WorkspaceRoot, record.Title);
    }

    public ValueTask<SessionHandle> ResumeSessionAsync(SessionId sessionId, CancellationToken cancellationToken) =>
        ResumeSessionAsync(sessionId, null, cancellationToken);

    public async ValueTask<SessionHandle> ResumeSessionAsync(
        SessionId sessionId, ModelSelection? modelOverride, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        using var lease = await LockSessionLifecycleAsync(sessionId, cancellationToken).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (_sessions.TryGetValue(sessionId, out var active))
        {
            if (modelOverride is not null)
                await SwitchModelAsync(active, modelOverride, cancellationToken).ConfigureAwait(false);
            return new SessionHandle(active.SessionId, active.WorkspaceRoot, active.Title);
        }

        using var owner = new PendingOwnership(_options.Store.AcquireSessionLease(sessionId));
        var record = await _options.Store.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Session {sessionId.Value} not found.");
        if (modelOverride is not null)
        {
            (await ResolveModelAsync(modelOverride).ConfigureAwait(false))
                .ValidateOptions(modelOverride.Options ?? new ModelCallOptions());
            record = record with { ModelSelection = modelOverride };
        }
        await CreateRuntimeAsync(record, owner, isNewSession: false, cancellationToken, modelOverride).ConfigureAwait(false);
        return new SessionHandle(record.Id, record.WorkspaceRoot, record.Title);
    }

    private static async Task SwitchModelAsync(SessionRuntime runtime, ModelSelection model, CancellationToken ct)
    {
        if (runtime.IsTurnActive || runtime.HasPendingInputs)
            throw new InvalidOperationException("Cannot override a model while this session has an active turn or queued input.");
        var ack = await runtime.SubmitAsync(
            new SwitchModelCommand(StrongId.NewCommandId(), runtime.SessionId, runtime.Revision, model), ct).ConfigureAwait(false);
        if (!ack.Accepted)
            throw new InvalidOperationException(ack.RejectionReason ?? "Failed to apply model override.");
    }

    private sealed class PendingOwnership(IDisposable? lease) : IDisposable
    {
        public void TransferTo(ConcurrentDictionary<SessionId, IDisposable> owners, SessionId sessionId)
        {
            if (lease is null)
                return;
            owners[sessionId] = lease;
            lease = null;
        }

        public void Dispose() => lease?.Dispose();
    }

    internal async ValueTask<IDisposable> LockSessionLifecycleAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        ResumeGate gate;
        lock (_resumeSync)
        {
            if (!_resumeGates.TryGetValue(sessionId, out gate!))
            {
                gate = new ResumeGate();
                _resumeGates.Add(sessionId, gate);
            }
            gate.Users++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new SessionLease(this, sessionId, gate);
        }
        catch
        {
            ReleaseSessionGate(sessionId, gate, entered: false);
            throw;
        }
    }

    private void ReleaseSessionGate(SessionId sessionId, ResumeGate gate, bool entered)
    {
        if (entered)
            gate.Semaphore.Release();
        lock (_resumeSync)
        {
            if (--gate.Users == 0)
            {
                _resumeGates.Remove(sessionId);
                gate.Semaphore.Dispose();
            }
        }
    }

    private sealed class SessionLease(AgentRuntime runtime, SessionId sessionId, ResumeGate gate) : IDisposable
    {
        public void Dispose() => runtime.ReleaseSessionGate(sessionId, gate, entered: true);
    }

    public async ValueTask<SessionHandle> ForkSessionAsync(
        SessionId sourceSessionId,
        MessageId boundaryMessageId,
        CancellationToken cancellationToken)
    {
        var parent = await _options.Store.GetSessionAsync(sourceSessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Session {sourceSessionId.Value} not found.");
        var stored = await _options.Store.LoadMessagesAsync(sourceSessionId, cancellationToken).ConfigureAwait(false);
        var active = SessionBranches.SelectActive(stored, parent.Branch);
        var boundaryIndex = -1;
        for (var index = 0; index < active.Count; index++)
        {
            if (active[index].Message.Id == boundaryMessageId)
            {
                boundaryIndex = index;
                break;
            }
        }
        if (boundaryIndex < 0 || active[boundaryIndex].Message.Role != MessageRole.Assistant)
        {
            throw new InvalidOperationException("Fork boundary must be an assistant message in the active conversation.");
        }

        var durable = await _options.Store.LoadDurableEventsAsync(sourceSessionId, cancellationToken).ConfigureAwait(false);
        var activeIds = active.Select(storedMessage => storedMessage.Message.Id).ToHashSet();
        var completedTails = SessionBranches.FindCompletedTurnTails(durable, activeIds);
        if (!completedTails.ContainsKey(boundaryMessageId))
        {
            throw new InvalidOperationException("Only a completed assistant turn can be forked.");
        }

        var copyEnd = boundaryIndex + 1;
        while (copyEnd < active.Count && !SessionRestore.IsRealUserTurn(active[copyEnd].Message))
        {
            copyEnd++;
        }
        if (copyEnd == active.Count
            && _sessions.TryGetValue(sourceSessionId, out var activeRuntime)
            && activeRuntime.IsTurnActive)
        {
            throw new InvalidOperationException("The active turn cannot be forked; wait for it to complete.");
        }

        var now = _options.Clock.GetUtcNow();
        var child = new SessionRecord(
            StrongId.NewSessionId(),
            parent.WorkspaceRoot,
            $"Fork of {parent.Title}",
            parent.PermissionMode,
            parent.ModelSelection,
            now,
            now,
            IsArchived: false,
            ParentSessionId: null,
            TitleSource: SessionTitleSource.Custom,
            Shell: parent.Shell,
            ForkedFromSessionId: parent.Id,
            ForkedFromMessageId: boundaryMessageId,
            ActiveWorkflows: parent.ActiveWorkflows,
            PlanEnabled: parent.PlanEnabled);
        var copied = active.Take(copyEnd).Select(storedMessage => storedMessage.Message).ToList();
        var events = new List<SequencedEvent>(copied.Count + completedTails.Count);
        long sequence = 1;
        foreach (var message in copied)
        {
            var committed = message.Role == MessageRole.User
                ? (SessionEvent)new UserMessageCommittedEvent(message)
                : new AssistantMessageCommittedEvent(message);
            events.Add(new SequencedEvent(sequence++, child.Id, message.CreatedAt, committed));
            if (completedTails.TryGetValue(message.Id, out var turnId))
            {
                events.Add(new SequencedEvent(sequence++, child.Id, message.CreatedAt,
                    new TurnCompletedEvent(turnId, TurnOutcome.Completed)));
            }
        }

        using var owner = new PendingOwnership(_options.Store.AcquireSessionLease(child.Id));
        await _options.Store.UpsertSessionAsync(child, cancellationToken).ConfigureAwait(false);
        try
        {
            if (copied.Count > 0)
            {
                await _options.Store.AppendMessagesAsync(child.Id, copied, 0, cancellationToken).ConfigureAwait(false);
            }
            if (events.Count > 0)
            {
                await _options.Store.AppendDurableEventsAsync(events, cancellationToken).ConfigureAwait(false);
            }
            await CreateRuntimeAsync(child, owner, isNewSession: false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await _options.Store.DeleteSessionAsync(child.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
            throw;
        }
        SessionListChanged?.Invoke();
        return new SessionHandle(child.Id, child.WorkspaceRoot, child.Title);
    }

    public ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(string? workspaceRoot, int limit, CancellationToken cancellationToken) =>
        _options.Store.ListSessionsAsync(workspaceRoot, limit, cancellationToken);

    public ValueTask<IReadOnlyList<SessionSummary>> FindSessionsByPrefixAsync(
        string prefix, bool includeArchived, CancellationToken cancellationToken) =>
        _options.Store.FindSessionsByPrefixAsync(prefix, includeArchived, cancellationToken);

    public ValueTask<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        string? workspaceRoot,
        int limit,
        SessionListKind kind,
        CancellationToken cancellationToken) =>
        _options.Store.ListSessionsAsync(workspaceRoot, limit, kind, cancellationToken);

    public async ValueTask RenameSessionAsync(SessionId sessionId, string title, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        using var lifecycle = await LockSessionLifecycleAsync(sessionId, cancellationToken).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (_sessions.TryGetValue(sessionId, out var runtime))
        {
            var ack = await runtime.SubmitAsync(
                new RenameSessionCommand(StrongId.NewCommandId(), sessionId, runtime.Revision, title), cancellationToken)
                .ConfigureAwait(false);
            if (!ack.Accepted)
                throw new InvalidOperationException(ack.RejectionReason ?? "Failed to rename session.");
            return;
        }
        using var owner = _options.Store.AcquireSessionLease(sessionId);
        if (!await _options.Store.TryUpdateSessionTitleAsync(sessionId, title, SessionTitleSource.Custom, cancellationToken)
            .ConfigureAwait(false))
            throw new InvalidOperationException($"Session {sessionId.Value} not found.");
        SessionTitleChanged?.Invoke(sessionId, title);
    }

    public async ValueTask SetSessionArchivedAsync(
        SessionId sessionId,
        bool archived,
        CancellationToken cancellationToken)
    {
        using var lifecycle = await LockSessionLifecycleAsync(sessionId, cancellationToken).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (_sessions.TryGetValue(sessionId, out var runtime))
        {
            await runtime.SetArchivedAsync(archived, cancellationToken).ConfigureAwait(false);
            SessionListChanged?.Invoke();
            return;
        }

        using var owner = _options.Store.AcquireSessionLease(sessionId);
        await _options.Store.SetSessionArchivedAsync(sessionId, archived, cancellationToken).ConfigureAwait(false);
        SessionListChanged?.Invoke();
    }

    public async ValueTask<int> ArchiveStaleSessionsAsync(
        TimeSpan olderThan,
        SessionId? keepOpen,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (olderThan < TimeSpan.FromDays(1))
        {
            olderThan = TimeSpan.FromDays(1);
        }

        var cutoff = _options.Clock.GetUtcNow() - olderThan;
        // Resident sessions keep their record in memory and would write it back on the next turn.
        var excluded = new HashSet<SessionId>(_sessions.Keys);
        if (keepOpen is { } open)
        {
            excluded.Add(open);
        }

        var archivedCount = await _options.Store.ArchiveSessionsUpdatedBeforeAsync(cutoff, excluded, cancellationToken)
            .ConfigureAwait(false);
        if (archivedCount > 0)
            SessionListChanged?.Invoke();
        return archivedCount;
    }

    public async ValueTask<int> UnloadIdleSessionsAsync(
        TimeSpan idleThreshold,
        SessionId? keepOpen,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        var now = _options.Clock.GetUtcNow();
        var unloaded = 0;
        foreach (var (sessionId, runtime) in _sessions.ToArray())
        {
            // Resident parents keep child transcripts observable.
            if ((keepOpen is { } open && sessionId == open)
                || !runtime.IsSafeToUnload
                || now - runtime.LastActivityUtc < idleThreshold
                || (runtime.ParentSessionId is { } parent && _sessions.ContainsKey(parent)))
                continue;
            if (await RemoveResidentSessionAsync(sessionId, runtime, idleThreshold, forgetSubagents: false,
                    cancellationToken).ConfigureAwait(false))
                unloaded++;
        }
        return unloaded;
    }

    private async ValueTask<bool> RemoveResidentSessionAsync(
        SessionId sessionId,
        SessionRuntime expected,
        TimeSpan? idleThreshold,
        bool forgetSubagents,
        CancellationToken cancellationToken)
    {
        using var sessionLease = await LockSessionLifecycleAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var leases = await LockSubagentChannelsAsync(sessionId, cancellationToken).ConfigureAwait(false);
        HashSet<AgentRuntime> children;
        SessionRuntime? removed;
        try
        {
            if (!_sessions.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, expected))
                return false;
            if (idleThreshold is { } threshold && (!current.IsSafeToUnload
                || _options.Clock.GetUtcNow() - current.LastActivityUtc < threshold
                || (current.ParentSessionId is { } parent && _sessions.ContainsKey(parent))))
                return false;
            if (!_sessions.TryRemove(sessionId, out removed))
                return false;
            children = DetachSubagentRuntimes(sessionId, leases, forgetSubagents);
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }

        // Terminal handlers also take delivery locks; disposal must not hold those locks.
        try
        {
            await removed.DisposeAsync().ConfigureAwait(false);
            foreach (var child in children)
                await child.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_sessionOwners.TryRemove(sessionId, out var owner))
                owner.Dispose();
        }
        if (!Volatile.Read(ref _disposed))
        {
            SessionActivityChanged?.Invoke(sessionId);
            if (removed.ParentSessionId is { } parent)
                NotifySessionActivityChanged(parent);
        }
        return true;
    }

    private async ValueTask<List<SubagentMessenger.ParentLease>> LockSubagentChannelsAsync(
        SessionId parent, CancellationToken cancellationToken)
    {
        var leases = new List<SubagentMessenger.ParentLease>();
        try
        {
            foreach (var messenger in _subagentMessengers.Keys)
            {
                if (await messenger.SuspendParentAsync(parent, cancellationToken).ConfigureAwait(false) is { } lease)
                    leases.Add(lease);
            }
            return leases;
        }
        catch
        {
            foreach (var lease in leases)
                lease.Dispose();
            throw;
        }
    }

    private HashSet<AgentRuntime> DetachSubagentRuntimes(
        SessionId parent, IReadOnlyList<SubagentMessenger.ParentLease> leases, bool forget)
    {
        var children = new HashSet<AgentRuntime>();
        foreach (var lease in leases)
            children.UnionWith(lease.DetachRuntimes(forget));
        foreach (var (key, reference) in _subagentRuntimes.ToArray())
        {
            if (key.Parent != parent || !_subagentRuntimes.TryRemove(key, out var removed))
                continue;
            removed.Dispose();
            if (removed.TryGetTarget(out var child))
                children.Add(child);
        }
        return children;
    }

    private async ValueTask DetachSubagentsAsync(SessionId parent, bool forget, CancellationToken cancellationToken)
    {
        using var sessionLease = await LockSessionLifecycleAsync(parent, cancellationToken).ConfigureAwait(false);
        var leases = await LockSubagentChannelsAsync(parent, cancellationToken).ConfigureAwait(false);
        HashSet<AgentRuntime> children;
        try
        {
            children = DetachSubagentRuntimes(parent, leases, forget);
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
        foreach (var child in children)
            await child.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask<int> CountArchivedSessionsAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        return _options.Store.CountArchivedSessionsAsync(cancellationToken);
    }

    public ValueTask<int> DeleteArchivedSessionsAsync(CancellationToken cancellationToken) =>
        DeleteArchivedSessionsAsync(null, cancellationToken);

    public async ValueTask<int> DeleteArchivedSessionsAsync(string? workspaceRoot, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

        var archived = await _options.Store
            .ListSessionsAsync(workspaceRoot, int.MaxValue, SessionListKind.Archived, cancellationToken)
            .ConfigureAwait(false);
        var archivedIds = archived.Select(summary => summary.Id).ToHashSet();
        var residents = _sessions.ToArray();
        var children = residents.Where(pair => pair.Value.ParentSessionId.HasValue)
            .ToLookup(pair => pair.Value.ParentSessionId!.Value, pair => pair.Key);
        var pending = new Queue<SessionId>(archivedIds);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in children[parent])
                if (archivedIds.Add(child))
                    pending.Enqueue(child);
        }
        foreach (var (sessionId, runtime) in residents)
        {
            if ((workspaceRoot is null && runtime.IsArchived) || archivedIds.Contains(sessionId))
                await RemoveResidentSessionAsync(sessionId, runtime, idleThreshold: null, forgetSubagents: true,
                    cancellationToken).ConfigureAwait(false);
        }
        foreach (var sessionId in archivedIds)
            await DetachSubagentsAsync(sessionId, forget: true, cancellationToken).ConfigureAwait(false);

        var deletion = await _options.Store.DeleteArchivedSessionsAsync(workspaceRoot, cancellationToken).ConfigureAwait(false);
        foreach (var sessionId in deletion.DeletedSessionIds)
        {
            SessionDeleted?.Invoke(sessionId);
            try
            {
                await _options.Artifacts
                    .DeleteSessionArtifactsAsync(sessionId, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is NotSupportedException or IOException or UnauthorizedAccessException)
            {
            }

            DeleteSessionOutputDirectory(_options.ToolOutputRoot, sessionId);
            if (!string.Equals(
                    _options.ToolOutputRoot, _options.SubagentOutputRoot, StringComparison.OrdinalIgnoreCase))
            {
                DeleteSessionOutputDirectory(_options.SubagentOutputRoot, sessionId);
            }
        }

        if (deletion.DeletedSessionIds.Count > 0)
            SessionListChanged?.Invoke();
        return deletion.ArchivedTaskCount;
    }

    private static void DeleteSessionOutputDirectory(string? root, SessionId sessionId)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return;
        }

        try
        {
            var fullRoot = Path.GetFullPath(root);
            var directory = Path.GetFullPath(Path.Combine(fullRoot, sessionId.Value));
            if (!string.Equals(Path.GetDirectoryName(directory), fullRoot, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(directory))
            {
                return;
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask<CommandAck> SubmitAsync(ConversationCommand command, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(command.SessionId, out var runtime))
        {
            return CommandAck.Rejected(command.CommandId, 0, "session is not active; resume it first");
        }
        return await runtime.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public IConversationProjection Subscribe(SessionId sessionId)
    {
        var runtime = GetActiveRuntime(sessionId)
            ?? throw new InvalidOperationException($"Session {sessionId.Value} is not active.");
        return runtime.CreateProjection();
    }

    public IConversationProjection? TryObserve(SessionId sessionId) =>
        _sessions.TryGetValue(sessionId, out var runtime) ? runtime.CreateProjection() : null;

    public ShellEnvironment? GetSessionShell(SessionId sessionId) =>
        !Volatile.Read(ref _disposed) && _sessions.TryGetValue(sessionId, out var runtime) ? runtime.Shell : null;

    public IReadOnlyList<BackgroundJobInfo> GetBackgroundJobs(SessionId sessionId) =>
        !Volatile.Read(ref _disposed) && _sessions.TryGetValue(sessionId, out var runtime)
            ? runtime.GetBackgroundJobs()
            : [];

    public SessionActivitySnapshot? GetSessionActivity(SessionId sessionId) =>
        !Volatile.Read(ref _disposed) && _sessions.TryGetValue(sessionId, out var runtime)
            ? GetActivitySnapshot(runtime, [], [])
            : null;

    public IReadOnlyList<SessionActivitySnapshot> GetSessionActivities()
    {
        if (Volatile.Read(ref _disposed))
            return [];

        var activities = new List<SessionActivitySnapshot>();
        foreach (var (_, session) in _sessions)
        {
            if (session.ParentSessionId is null && GetActivitySnapshot(session, [], []) is { } snapshot)
                activities.Add(snapshot);
        }
        return Volatile.Read(ref _disposed) ? [] : activities;
    }

    private SessionActivitySnapshot? GetActivitySnapshot(
        SessionRuntime session,
        HashSet<SessionId> visited,
        HashSet<SubagentId> runningSubagents)
    {
        if (Volatile.Read(ref _disposed) || !visited.Add(session.SessionId)
            || session.ActivitySnapshot(runningSubagents) is not { } snapshot)
            return null;

        var active = snapshot.HasActiveWork;
        var jobs = snapshot.RunningJobCount;
        var subagents = snapshot.RunningSubagentCount;
        var awaitingConfirmation = snapshot.IsAwaitingConfirmation;
        var startedAt = snapshot.ActiveWorkStartedAt;
        var lastActivity = snapshot.LastActivityUtc;

        foreach (var (_, child) in _sessions)
        {
            if (child.ParentSessionId == session.SessionId)
                IncludeChild(this, child);
        }
        foreach (var (key, reference) in _subagentRuntimes)
        {
            if (key.Parent == session.SessionId && reference.TryGetTarget(out var childRuntime)
                && childRuntime._sessions.TryGetValue(key.Child, out var child)
                && child.ParentSessionId == session.SessionId)
                IncludeChild(childRuntime, child);
        }

        if (Volatile.Read(ref _disposed) || session.IsDisposed)
            return null;
        return snapshot with
        {
            LastActivityUtc = lastActivity,
            RunningJobCount = jobs,
            RunningSubagentCount = subagents,
            IsAwaitingConfirmation = awaitingConfirmation,
            ActiveWorkStartedAt = startedAt,
            HasActiveWork = active,
        };

        void IncludeChild(AgentRuntime owner, SessionRuntime child)
        {
            if (owner.GetActivitySnapshot(child, visited, runningSubagents) is not { } childSnapshot)
                return;
            active |= childSnapshot.HasActiveWork;
            jobs += childSnapshot.RunningJobCount;
            subagents += childSnapshot.RunningSubagentCount;
            awaitingConfirmation |= childSnapshot.IsAwaitingConfirmation;
            if (childSnapshot.ActiveWorkStartedAt is { } childStart && (startedAt is null || childStart < startedAt))
                startedAt = childStart;
            if (childSnapshot.LastActivityUtc > lastActivity)
                lastActivity = childSnapshot.LastActivityUtc;
        }
    }

    public event Action<SessionId>? SessionActivityChanged;

    public event Action<SessionId, string>? SessionTitleChanged;

    public event Action? SessionListChanged;

    public event Action<SessionId>? SessionDeleted;

    public bool StopBackgroundJob(SessionId sessionId, BackgroundJobId jobId) =>
        !Volatile.Read(ref _disposed) && _sessions.TryGetValue(sessionId, out var runtime) && runtime.StopBackgroundJob(jobId);

    public async ValueTask<bool> TryStopSubagentAsync(SessionId sessionId, string taskId)
    {
        if (Volatile.Read(ref _disposed) || !_sessions.TryGetValue(sessionId, out var runtime))
            return false;
        return await runtime.TryStopSubagentAsync(taskId).ConfigureAwait(false);
    }

    public IConversationProjection? TryObserveSubagent(SessionId parentSessionId, SessionId childSessionId)
    {
        if (Volatile.Read(ref _disposed) || !_sessions.ContainsKey(parentSessionId) ||
            !_subagentRuntimes.TryGetValue((parentSessionId, childSessionId), out var reference) ||
            !reference.TryGetTarget(out var runtime) || Volatile.Read(ref runtime._disposed))
            return null;

        return runtime.TryObserve(childSessionId);
    }

    private SessionRuntime? GetActiveRuntime(SessionId sessionId) =>
        _sessions.TryGetValue(sessionId, out var runtime) ? runtime : null;

    private async Task<SessionRuntime> CreateRuntimeAsync(
        SessionRecord record, PendingOwnership owner, bool isNewSession, CancellationToken cancellationToken,
        ModelSelection? modelOverride = null)
    {
        var tools = _tools;
        if (_options.SessionToolsProvider is { } sessionTools)
        {
            var additional = await sessionTools(cancellationToken).ConfigureAwait(false);
            if (additional.Count > 0)
                tools = new ToolRegistry([.. _options.Tools, .. additional]);
        }
        var runtime = await SessionRuntime.CreateAsync(record, new SessionRuntimeDeps(
            _options.Store,
            ResolveModelAsync,
            tools,
            _options.WorkspaceFactory(record.WorkspaceRoot),
            _options.PermissionRules,
            _options.Clock,
            _logging.CreateLogger<SessionRuntime>(),
            new SessionRuntimeOptions
            {
                AgentInstructions = RenderAgentInstructions(record.WorkspaceRoot),
                CustomSystemPrompt = _options.CustomSystemPrompt,
                CustomSystemPromptFactory = _options.CustomSystemPromptFactory,
                ShellName = _options.ShellName,
                ToolOutputRoot = _options.ToolOutputRoot,
                ResolveShell = _options.ResolveShell,
                GitSnapshot = _options.GitSnapshotProvider?.Invoke(record.WorkspaceRoot),
                SkillsListing = _options.SkillsListing,
                UserSkillsBase = _options.UserSkillsBase,
                UserDataDirectory = _options.UserDataDirectory,
                DisabledSkillPathsProvider = _options.DisabledSkillPathsProvider,
                DefaultModel = Volatile.Read(ref _defaultModel),
                SessionTitleGenerationEnabled = _options.SessionTitleGenerationEnabled,
                SessionTitleGenerationTimeout = _options.SessionTitleGenerationTimeout,
                InteractionTimeout = _options.InteractionTimeout,
                Workflows = _options.Workflows,
            },
            _options.Artifacts,
            _options.TodoStore,
            _options.PlanFileStore),
            CancellationToken.None,
            persistStartEvents: isNewSession).ConfigureAwait(false);
        try
        {
            if (modelOverride is not null)
                await SwitchModelAsync(runtime, modelOverride, cancellationToken).ConfigureAwait(false);
            lock (_resumeSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                runtime.TurnStarted += OnSessionTurnStarted;
                runtime.TurnFinished += OnSessionTurnFinished;
                runtime.ActivityChanged += OnSessionActivityChanged;
                runtime.TitleChanged += OnSessionTitleChanged;
                owner.TransferTo(_sessionOwners, runtime.SessionId);
                _sessions[runtime.SessionId] = runtime;
            }
        }
        catch
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        foreach (var messenger in _subagentMessengers.Keys)
            messenger.ActivateParent(runtime.SessionId);
        NotifySessionActivityChanged(runtime.SessionId);
        return runtime;
    }

    private void OnSessionTitleChanged(SessionRuntime runtime, string title)
    {
        SessionTitleChanged?.Invoke(runtime.SessionId, title);
        NotifySessionActivityChanged(runtime.SessionId);
    }

    private void OnSessionTurnStarted(SessionRuntime runtime) =>
        NotifySessionActivityChanged(runtime.SessionId);

    private void OnSessionActivityChanged(SessionRuntime runtime) =>
        NotifySessionActivityChanged(runtime.SessionId);

    private ValueTask OnSessionTurnFinished(SessionRuntime runtime, TurnOutcome outcome)
    {
        NotifySessionActivityChanged(runtime.SessionId);
        return ValueTask.CompletedTask;
    }

    private void NotifySessionActivityChanged(SessionId sessionId)
    {
        HashSet<SessionId> visited = [];
        while (!Volatile.Read(ref _disposed) && visited.Add(sessionId)
            && _sessions.TryGetValue(sessionId, out var session))
        {
            SessionActivityChanged?.Invoke(sessionId);
            if (session.ParentSessionId is not { } parent)
                break;
            sessionId = parent;
        }
    }

    // A host-provided AgentInstructions value is treated as the workspace source verbatim;
    // otherwise instructions are discovered on disk (user scope first, then workspace walk-up).
    private string? RenderAgentInstructions(string workspaceRoot)
    {
        var sources = _options.AgentInstructions is { Length: > 0 } raw
            ? [new AgentInstructionSource("AGENTS.md", "AGENTS.md", raw, Truncated: false, AgentInstructionScope.Workspace)]
            : AgentInstructionsLoader.Load(workspaceRoot, userDataDirectory: _options.UserDataDirectory);
        return AgentsMdSection.Render(sources);
    }

    internal AgentRuntimeOptions Options => _options;

    internal void RegisterSubagentMessenger(SubagentMessenger messenger) => _subagentMessengers.TryAdd(messenger, 0);

    internal void RegisterSubagentRuntime(SessionId parentSessionId, SessionId childSessionId, AgentRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) || !_sessions.ContainsKey(parentSessionId))
            return;

        var key = (parentSessionId, childSessionId);
        var subscription = new SubagentActivitySubscription(this, key, runtime);
        _subagentRuntimes.AddOrUpdate(key, subscription, (_, previous) =>
        {
            previous.Dispose();
            return subscription;
        });
        if (Volatile.Read(ref _disposed))
        {
            if (_subagentRuntimes.TryRemove(key, out var removed))
                removed.Dispose();
            return;
        }
        NotifySessionActivityChanged(parentSessionId);
    }

    private sealed class SubagentActivitySubscription : IDisposable
    {
        private readonly WeakReference<AgentRuntime> _owner;
        private readonly WeakReference<AgentRuntime> _runtime;
        private readonly (SessionId Parent, SessionId Child) _key;

        public SubagentActivitySubscription(AgentRuntime owner, (SessionId Parent, SessionId Child) key, AgentRuntime runtime)
        {
            _owner = new(owner);
            _runtime = new(runtime);
            _key = key;
            runtime.SessionActivityChanged += OnActivityChanged;
        }

        public bool TryGetTarget(out AgentRuntime runtime) => _runtime.TryGetTarget(out runtime!);

        private void OnActivityChanged(SessionId sessionId)
        {
            if (sessionId == _key.Child && _owner.TryGetTarget(out var owner)
                && owner._subagentRuntimes.TryGetValue(_key, out var current) && ReferenceEquals(current, this))
                owner.NotifySessionActivityChanged(_key.Parent);
        }

        public void Dispose()
        {
            if (_runtime.TryGetTarget(out var runtime))
                runtime.SessionActivityChanged -= OnActivityChanged;
        }
    }

    internal SessionRuntime? GetSession(SessionId sessionId) =>
        _sessions.TryGetValue(sessionId, out var runtime) ? runtime : null;

    internal IReadOnlyList<IModelProvider> CurrentProviders => Volatile.Read(ref _providers);

    public void ApplyProviderConfiguration(IReadOnlyList<IModelProvider> providers, ModelSelection? defaultModel)
    {
        ArgumentNullException.ThrowIfNull(providers);
        Volatile.Write(ref _providers, providers);
        Volatile.Write(ref _defaultModel, defaultModel);
        Interlocked.Increment(ref _providerGeneration);
        _modelCache.Clear();
    }

    internal async Task<IChatModel> ResolveModelAsync(ModelSelection? selection)
    {
        selection ??= Volatile.Read(ref _defaultModel) ?? throw new InvalidOperationException("No model configured.");
        var generation = Volatile.Read(ref _providerGeneration);
        var key = (generation, selection.ProviderId, selection.ModelId);
        if (_modelCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var provider = CurrentProviders.FirstOrDefault(p => string.Equals(p.Id, selection.ProviderId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No provider registered for '{selection.ProviderId}'.");
        var bound = await provider.BindAsync(selection, CancellationToken.None).ConfigureAwait(false);
        // Concurrent first binds may both run, like GetOrAdd's factory; every caller still
        // observes the first instance that landed in the cache.
        return _modelCache.GetOrAdd(key, bound);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_resumeSync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        foreach (var (sessionId, runtime) in _sessions.ToArray())
            await RemoveResidentSessionAsync(sessionId, runtime, idleThreshold: null, forgetSubagents: true,
                CancellationToken.None).ConfigureAwait(false);
        foreach (var parent in _subagentMessengers.Keys.SelectMany(messenger => messenger.ParentIds).Distinct())
            await DetachSubagentsAsync(parent, forget: true, CancellationToken.None).ConfigureAwait(false);
        foreach (var subscription in _subagentRuntimes.Values)
            subscription.Dispose();
        _subagentRuntimes.Clear();
        _subagentMessengers.Clear();
        if (_options.OwnsStore)
        {
            if (_options.Store is IAsyncDisposable asyncStore)
                await asyncStore.DisposeAsync().ConfigureAwait(false);
            else if (_options.Store is IDisposable store)
                store.Dispose();
        }
    }
}
