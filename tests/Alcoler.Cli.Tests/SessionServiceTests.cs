using Alcoler.Adapters.Storage;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Storage;
using Alcoler.Kernel.Runtime;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class SessionServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("alcoler-sessions-");
    private static readonly WorkbenchConfig Config = new(
        [new WorkbenchProviderConfig("openai-compatible", "https://example.invalid/v1", null,
            [new WorkbenchModelConfig("default"), new WorkbenchModelConfig("other", ReasoningLevels: ["low", "high"])],
            Id: "local")]);

    public void Dispose() => _root.Delete(recursive: true);

    private AgentRuntime CreateRuntime(SqliteSessionStore store)
    {
        var artifacts = new FileArtifactStore(_root.FullName);
        return new AgentRuntime(new AgentRuntimeOptions
        {
            Store = store,
            Artifacts = artifacts,
            Providers = RuntimeHost.BuildProviders(Config),
            Tools = [],
            AgentInstructions = "Test session.",
            WorkspaceFactory = root => new WorkspaceToolEnvironment(root, artifacts),
        });
    }

    private SessionRecord NewRecord(string id, int time, ModelSelection? model = null)
    {
        var timestamp = DateTimeOffset.UnixEpoch.AddSeconds(time);
        return new SessionRecord(new SessionId(id), _root.FullName, "Saved", PermissionMode.Build,
            model, timestamp, timestamp);
    }

    [Fact]
    public async Task PrefixLookupIncludesOldAndArchivedSessionsAndReportsDistinctIds()
    {
        var ct = CancellationToken.None;
        await using var store = new SqliteSessionStore(Path.Combine(_root.FullName, "db.sqlite"));
        await store.InitializeAsync(ct);
        await using var runtime = CreateRuntime(store);

        var first = NewRecord("sess_aaaaaaaa000000000000000000000000", 0);
        var second = NewRecord("sess_aaaaaaaa111111111111111111111111", 501);
        await store.UpsertSessionAsync(first, ct);
        for (var i = 1; i <= 500; i++)
            await store.UpsertSessionAsync(NewRecord($"sess_{i:x32}", i), ct);
        await store.UpsertSessionAsync(second, ct);

        var exact = await SessionService.ResolveSessionSummaryAsync(runtime, first.Id.Value, false, ct);
        Assert.Equal(first.Id, exact.Id);
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SessionService.ResolveSessionSummaryAsync(runtime, "sess_aaaaaaaa", false, ct));
        Assert.Contains(first.Id.Value, conflict.Message);
        Assert.Contains(second.Id.Value, conflict.Message);

        await runtime.SetSessionArchivedAsync(first.Id, true, ct);
        Assert.Equal(second.Id, (await SessionService.ResolveSessionSummaryAsync(runtime, "sess_aaaaaaaa", false, ct)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SessionService.ResolveSessionSummaryAsync(runtime, "sess_aaaaaaaa", true, ct));
        var archived = await SessionService.FindAsync(runtime, _root.FullName, "sess_aaaaaaaa0", false, ct);
        Assert.Equal(first.Id, archived!.Id);
    }

    [Fact]
    public async Task ExactIdWinsAndPrefixCharactersAreLiteral()
    {
        var ct = CancellationToken.None;
        await using var store = new SqliteSessionStore(Path.Combine(_root.FullName, "db.sqlite"));
        await store.InitializeAsync(ct);
        await using var runtime = CreateRuntime(store);
        var exact = NewRecord("sess_ABC", 0) with { IsArchived = true };
        await store.UpsertSessionAsync(exact, ct);
        for (var i = 1; i <= 8; i++)
            await store.UpsertSessionAsync(NewRecord($"sess_abc{i}", i), ct);
        var found = await SessionService.ResolveSessionSummaryAsync(runtime, "  sess_abc ", true, ct);
        Assert.Equal(exact.Id, found.Id);
        foreach (var literal in new[] { "sess_abc%", "sess_abc_" })
        {
            var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SessionService.ResolveSessionSummaryAsync(runtime, literal, true, ct));
            Assert.Contains("was not found", missing.Message);
        }
    }

    [Fact]
    public async Task ContinueUsesTheLatestActiveSessionInTheNormalizedWorkspace()
    {
        var ct = CancellationToken.None;
        await using var store = new SqliteSessionStore(Path.Combine(_root.FullName, "db.sqlite"));
        await store.InitializeAsync(ct);
        await using var runtime = CreateRuntime(store);
        var root = _root.FullName;
        var alternate = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        var expected = NewRecord("selected", 2) with { WorkspaceRoot = alternate + Path.DirectorySeparatorChar };
        await store.UpsertSessionAsync(NewRecord("older", 1), ct);
        await store.UpsertSessionAsync(expected, ct);
        await store.UpsertSessionAsync(NewRecord("archived", 3) with { IsArchived = true }, ct);
        await store.UpsertSessionAsync(NewRecord("other", 4) with { WorkspaceRoot = Path.Combine(root, "other") }, ct);

        Assert.Equal(root, SessionService.NormalizeWorkspaceRoot("sub/../", root));
        var drive = Path.GetPathRoot(root)!;
        Assert.Equal(drive, SessionService.NormalizeWorkspaceRoot(null, drive));
        var latest = await SessionService.FindAsync(runtime, root, null, true, ct);
        Assert.Equal(expected.Id, latest!.Id);
        Assert.Null(await SessionService.FindAsync(runtime, root, null, false, ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumeAppliesTheSelectionBeforeBindingTheStoredModel(bool replaceRemoved)
    {
        var ct = CancellationToken.None;
        await using var store = new SqliteSessionStore(Path.Combine(_root.FullName, "db.sqlite"));
        await store.InitializeAsync(ct);
        await using var runtime = CreateRuntime(store);
        var oldModel = replaceRemoved
            ? new ModelSelection("deleted", "old")
            : new ModelSelection("local", "other", new ModelCallOptions("high", 512));
        var saved = NewRecord("sess_1234", 0, oldModel);
        await store.UpsertSessionAsync(saved, ct);

        var summary = await SessionService.FindAsync(runtime, _root.FullName, replaceRemoved ? "sess_12" : null, !replaceRemoved, ct);
        Assert.NotNull(summary);
        Assert.True(ModelResolver.TryResolve(Config, replaceRemoved ? "local:other" : null, "low",
            out var selected, out _, summary.ModelSelection));
        var handle = await SessionService.OpenAsync(runtime, summary, new SessionOptions(_root.FullName, ModelSelection: selected), ct);
        Assert.Equal(saved.Id, handle.Id);
        using var projection = runtime.Subscribe(handle.Id);
        var expected = new ModelSelection("local", "other", new ModelCallOptions("low", replaceRemoved ? null : 512));
        Assert.Equal(expected, projection.Snapshot().State.ModelSelection);
        Assert.Equal(expected, (await store.GetSessionAsync(saved.Id, ct))!.ModelSelection);
    }
}
