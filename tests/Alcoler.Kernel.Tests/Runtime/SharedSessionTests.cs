using Alcoler.Adapters.Storage;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Storage;
using Alcoler.Kernel.Tests.EndToEnd;
using Xunit;

namespace Alcoler.Kernel.Tests.Runtime;

public sealed class SharedSessionTests
{
    [Fact]
    public async Task SimultaneousFirstOpenersUseOneSchema()
    {
        await using var harness = TestHarness.Create();
        using var start = new ManualResetEventSlim();
        var openers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await using var store = new SqliteSessionStore(harness.DatabasePath);
            start.Wait();
            await store.InitializeAsync(default);
            await store.UpsertSessionAsync(Record(harness.Root), default);
        })).ToArray();
        start.Set();
        await Task.WhenAll(openers);
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        Assert.Equal(4, (await store.ListSessionsAsync(null, 10, default)).Count);
    }

    [Fact]
    public async Task OwnedStoreClosesAfterRuntimeDisposal()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        var runtime = TestHarness.BuildRuntimeFor(harness.ScriptedModel, harness.Root, store, o => o with { OwnsStore = true });
        var session = await runtime.CreateSessionAsync(new SessionOptions(harness.Root), default);
        await runtime.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.GetSessionAsync(session.Id, default).AsTask());
        await using var second = harness.BuildRuntime();
        await second.ResumeSessionAsync(session.Id, default);
    }

    [Fact]
    public async Task QueuedInputPreventsColdModelOverrideWithoutChangingTheSession()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        var record = Record(harness.Root);
        await store.UpsertSessionAsync(record, default);
        var input = new QueuedInput(StrongId.NewCommandId(), "Pending", record.UpdatedAt);
        await store.AppendDurableEventsAsync(
            [new SequencedEvent(1, record.Id, record.UpdatedAt, new InputQueuedEvent(input))], default);
        await using var runtime = harness.BuildRuntime();
        var model = new ModelSelection("scripted", "test-model");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResumeSessionAsync(record.Id, model, default).AsTask());
        Assert.Null(runtime.TryObserve(record.Id));
        Assert.Equal(record, await store.GetSessionAsync(record.Id, default));
        Assert.Single(await store.LoadDurableEventsAsync(record.Id, default));
    }

    [Fact]
    public async Task PrefixSearchUsesLiteralIdsAndIncludesOnlyTopLevelSessions()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        var exact = Record(harness.Root) with { Id = new SessionId("sess_a"), IsArchived = true };
        await store.UpsertSessionAsync(exact, default);
        await store.UpsertSessionAsync(Record(harness.Root) with { Id = new SessionId("sessXa") }, default);
        await store.UpsertSessionAsync(Record(harness.Root) with { Id = new SessionId("sess_a0"), ParentSessionId = exact.Id }, default);
        for (var i = 1; i <= 10; i++)
            await store.UpsertSessionAsync(Record(harness.Root) with { Id = new SessionId($"sess_a{i}") }, default);
        await using var runtime = harness.BuildRuntime();
        var hits = await runtime.FindSessionsByPrefixAsync("SESS_A", true, default);
        Assert.Equal(6, hits.Count);
        Assert.Equal(exact.Id, hits[0].Id);
        Assert.Equal("sess_a1", hits[1].Id.Value);
        Assert.DoesNotContain(await runtime.FindSessionsByPrefixAsync("sess_a", false, default), s => s.IsArchived);
    }

    [Fact]
    public async Task SessionOwnershipIsExclusiveUntilUnloadOrDisposal()
    {
        await using var harness = TestHarness.Create();
        await using var first = harness.BuildRuntime();
        await using var second = harness.BuildRuntime();
        var session = await first.CreateSessionAsync(new SessionOptions(harness.Root), default);
        var other = await second.CreateSessionAsync(new SessionOptions(harness.Root), default);
        Assert.NotEqual(session.Id, other.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => second.ResumeSessionAsync(session.Id, default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.RenameSessionAsync(session.Id, "busy", default).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.SetSessionArchivedAsync(session.Id, true, default).AsTask());
        Assert.Null(second.TryObserve(session.Id));
        await first.RenameSessionAsync(session.Id, "New title", default);
        Assert.Equal(1, await first.UnloadIdleSessionsAsync(TimeSpan.Zero, null, default));
        Assert.Equal("New title", (await second.ResumeSessionAsync(session.Id, default)).Title);
        await second.DisposeAsync();
        Assert.Equal(session.Id, (await first.ResumeSessionAsync(session.Id, default)).Id);
    }

    [Fact]
    public async Task ColdRenameAndModelOverrideWorkWhenOldProviderIsGone()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        var record = Record(harness.Root) with { ModelSelection = new ModelSelection("removed", "old") };
        await store.UpsertSessionAsync(record, default);
        await using var first = harness.BuildRuntime();
        await using var second = harness.BuildRuntime();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.ResumeSessionAsync(record.Id, default).AsTask());
        await second.RenameSessionAsync(record.Id, "Updated", default);
        Assert.Null(second.TryObserve(record.Id));
        Assert.Empty(await store.LoadDurableEventsAsync(record.Id, default));
        Assert.Equal(record with { Title = "Updated" }, await store.GetSessionAsync(record.Id, default));

        var replacement = new ModelSelection("scripted", "test-model");
        await second.ResumeSessionAsync(record.Id, replacement, default);
        using var projection = second.Subscribe(record.Id);
        Assert.Equal(replacement, projection.Snapshot().State.ModelSelection);
        Assert.Equal(replacement, (await store.GetSessionAsync(record.Id, default))!.ModelSelection);
    }

    [Fact]
    public async Task MaintenanceCannotChangeAnotherOwnersSession()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        var busy = Record(harness.Root);
        var available = Record(harness.Root);
        await store.UpsertSessionAsync(busy, default);
        await store.UpsertSessionAsync(available, default);
        await using var owner = harness.BuildRuntime();
        await using var maintenance = harness.BuildRuntime();
        await owner.ResumeSessionAsync(busy.Id, default);
        Assert.Equal(1, await maintenance.ArchiveStaleSessionsAsync(TimeSpan.FromDays(1), null, default));
        Assert.False((await store.GetSessionAsync(busy.Id, default))!.IsArchived);
        await owner.SetSessionArchivedAsync(busy.Id, true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => maintenance.DeleteArchivedSessionsAsync(default).AsTask());
        Assert.Equal(2, await maintenance.CountArchivedSessionsAsync(default));
        await owner.DisposeAsync();
        Assert.Equal(2, await maintenance.DeleteArchivedSessionsAsync(default));
    }

    [Fact]
    public async Task WorkspacePurgeRemovesOnlyThatWorkspaceAndItsSubagents()
    {
        await using var harness = TestHarness.Create();
        await using var store = new SqliteSessionStore(harness.DatabasePath);
        await store.InitializeAsync(default);
        var target = Record(harness.Root + Path.DirectorySeparatorChar) with { IsArchived = true };
        var child = Record(harness.Root) with { ParentSessionId = target.Id };
        var other = Record(Path.Combine(harness.Root, "other")) with { IsArchived = true };
        foreach (var record in new[] { target, child, other })
            await store.UpsertSessionAsync(record, default);
        await using var runtime = harness.BuildRuntime();
        await runtime.ResumeSessionAsync(target.Id, default);
        await runtime.ResumeSessionAsync(child.Id, default);
        await runtime.ResumeSessionAsync(other.Id, default);
        var match = Assert.Single(await runtime.ListSessionsAsync(harness.Root, 1, SessionListKind.Archived, default));
        Assert.Equal(target.Id, match.Id);
        Assert.Equal(1, await runtime.DeleteArchivedSessionsAsync(harness.Root, default));
        Assert.Null(await store.GetSessionAsync(target.Id, default));
        Assert.Null(await store.GetSessionAsync(child.Id, default));
        Assert.Null(runtime.TryObserve(child.Id));
        Assert.NotNull(await store.GetSessionAsync(other.Id, default));
        using var projection = runtime.Subscribe(other.Id);
        Assert.Equal(other.Title, projection.Snapshot().State.Title);
    }

    private static SessionRecord Record(string root)
    {
        var now = DateTimeOffset.UtcNow.AddDays(-7);
        return new SessionRecord(StrongId.NewSessionId(), root, "Shared", PermissionMode.Edit, null, now, now);
    }
}
