using System.Text.Json;
using Alcoler.Contracts.Browser;
using Alcoler.Contracts.Identifiers;
using Xunit;

namespace Alcoler.Browser.Tests;

public sealed class BrowserControllerTests
{
    private static readonly SessionId First = new("session_first");
    private static readonly SessionId Second = new("session_second");

    [Fact]
    public async Task Tabs_AreOwnedByTheirSession()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var first = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var second = await controller.ExecuteAsync(Second, Command("new_tab"), default);
        Assert.True(first.Ok, first.Error);
        Assert.True(second.Ok, second.Error);
        Assert.NotEqual(first.TabId, second.TabId);
        var forbidden = await controller.ExecuteAsync(Second, Command("select_tab", first.TabId), default);
        Assert.False(forbidden.Ok);
        Assert.Contains("does not belong", forbidden.Error);
        Assert.Equal(second.TabId, controller.GetStatus(Second)!.ActiveTabId);
        Assert.Equal(2, host.Pages.Count);
    }

    [Fact]
    public async Task ClosingSelectedTab_SelectsRemainingTab_AndClosesNativePage()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var first = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var second = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var closed = await controller.ExecuteAsync(First, Command("close_tab", second.TabId), default);
        Assert.True(closed.Ok, closed.Error);
        Assert.Equal(first.TabId, controller.GetStatus(First)!.ActiveTabId);
        Assert.Equal(second.TabId, Assert.Single(host.Closed));
        Assert.Single(controller.GetStatus(First)!.Tabs!);
    }

    [Fact]
    public async Task SelectingTab_PublishesSelectedStatusBeforeShowingNativePage()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var first = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var second = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.Empty(host.Shown);
        string? selectedAtShow = null;
        host.Showing = _ => selectedAtShow = controller.GetStatus(First)?.ActiveTabId;

        var selected = await controller.ExecuteAsync(First,
            Command("select_tab", first.TabId) with { UserInitiated = true }, default);

        Assert.True(selected.Ok, selected.Error);
        Assert.Equal(first.TabId, selectedAtShow);
        Assert.Equal(first.TabId, Assert.Single(host.Shown));
        var automatic = await controller.ExecuteAsync(First, Command("select_tab", second.TabId), default);
        Assert.True(automatic.Ok, automatic.Error);
        Assert.Equal(second.TabId, controller.GetStatus(First)!.ActiveTabId);
        Assert.Single(host.Shown);
    }

    [Fact]
    public async Task OpenPopupAsync_ForwardsTheHostTargetIdForAdoption()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var opener = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(opener.Ok, opener.Error);
        var popup = await controller.OpenPopupAsync(First, opener.TabId!, "about:blank", default, adoptTargetId: "POP9");
        Assert.True(popup.Ok, popup.Error);
        Assert.Equal((popup.TabId!, "POP9"), Assert.Single(host.Adoptions));
        Assert.Equal(2, host.Pages.Count);
        var plain = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(plain.Ok, plain.Error);
        Assert.Single(host.Adoptions);
    }

    [Fact]
    public async Task Cap_IsAtomicAcrossSessions_AndClosingReleasesSlot()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var results = await Task.WhenAll(Enumerable.Range(0, 40).Select(index => controller.ExecuteAsync(
            new SessionId($"session_{index}"), Command("new_tab"), default)));
        Assert.Equal(32, results.Count(result => result.Ok));
        Assert.Equal(32, host.Pages.Count);
        var existing = results.First(result => result.Ok);
        var owner = host.Owners[existing.TabId!];
        Assert.True((await controller.ExecuteAsync(owner, Command("close_tab", existing.TabId), default)).Ok);
        Assert.True((await controller.ExecuteAsync(First, Command("new_tab"), default)).Ok);
    }

    [Fact]
    public async Task Finalize_KeepsUnlistedTabs()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var first = await controller.ExecuteAsync(First, Command("new_tab"), default);
        await controller.ExecuteAsync(First, Command("new_tab"), default);
        var input = BrowserJson.Element(new Dictionary<string, object?> { ["keep"] = new[] { first.TabId } });
        var result = await controller.ExecuteAsync(First, new BrowserCommandAction("finalize", input), default);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, controller.GetStatus(First)!.Tabs!.Count);
        Assert.Empty(host.Closed);
    }

    [Fact]
    public async Task FailedCreation_ReleasesReservedSlotAndDoesNotLeaveTab()
    {
        using var host = new TestHost { FailCreation = true };
        using var controller = new BrowserController(host);
        var failure = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.False(failure.Ok);
        Assert.Empty(controller.GetStatus(First)!.Tabs!);
        Assert.Equal(BrowserSessionState.Failed, controller.GetStatus(First)!.State);
        host.FailCreation = false;
        var success = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(success.Ok, success.Error);
        Assert.Equal(BrowserSessionState.Launched, controller.GetStatus(First)!.State);
    }

    [Fact]
    public async Task NativeClose_UpdatesStatus_AndRejectsStaleTab()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        host.Pages[tab.TabId!].Raise("Host.closed");
        Assert.Empty(controller.GetStatus(First)!.Tabs!);
        Assert.Null(controller.GetStatus(First)!.ActiveTabId);
        Assert.False((await controller.ExecuteAsync(First, Command("select_tab", tab.TabId), default)).Ok);
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
    }

    [Fact]
    public async Task Popup_RequiresLiveOpener_AndRejectsExternalProtocols()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.False((await controller.OpenPopupAsync(Second, tab.TabId!, "https://example.com", default)).Ok);
        var invalid = await controller.OpenPopupAsync(First, tab.TabId!, "file:///C:/secret", default);
        Assert.False(invalid.Ok);
        Assert.Single(host.Pages);
    }

    [Fact]
    public async Task PopupAtTheTabCapRejectsItsNativeTargetWithoutClosingRetainedTabs()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var opener = await controller.ExecuteAsync(First, Command("new_tab"), default);
        for (var i = 1; i < 32; i++) Assert.True((await controller.ExecuteAsync(First, Command("new_tab"), default)).Ok);
        await controller.ExecuteAsync(First, new BrowserCommandAction("finalize", BrowserJson.Element(
            new Dictionary<string, object?> { ["keep"] = new[] { opener.TabId } })), default);
        var rejected = await controller.OpenPopupAsync(First, opener.TabId!, "https://example.test/popup", default, "POP-CAP");
        Assert.False(rejected.Ok);
        Assert.Contains("32-tab limit", rejected.Error);
        Assert.Equal((First, "POP-CAP"), Assert.Single(host.RejectedPopups));
        Assert.Equal(32, host.Pages.Count);
        Assert.Empty(host.Closed);
    }

    [Theory]
    [InlineData("missing-session")]
    [InlineData("missing-opener")]
    [InlineData("unsafe-url")]
    [InlineData("canceled")]
    [InlineData("creation-failed")]
    public async Task RejectedPopupAlwaysCleansItsTargetUsingIndependentCancellation(string reason)
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var opener = await controller.ExecuteAsync(First, Command("new_tab"), default);
        using var cancellation = new CancellationTokenSource();
        if (reason == "canceled") cancellation.Cancel();
        host.FailCreation = reason == "creation-failed";
        var pending = controller.OpenPopupAsync(reason == "missing-session" ? Second : First,
            reason == "missing-opener" ? "missing" : opener.TabId!,
            reason == "unsafe-url" ? "file:///secret" : "https://example.test/popup", cancellation.Token, "REJECT");
        if (reason == "canceled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else Assert.False((await pending).Ok);
        Assert.Equal((reason == "missing-session" ? Second : First, "REJECT"), Assert.Single(host.RejectedPopups));
        Assert.False(host.RejectionTokenWasCanceled);
        Assert.Single(host.Pages);
    }

    [Fact]
    public async Task RejectionCleanupFailureDoesNotReplaceThePopupFailure()
    {
        using var host = new TestHost { FailRejection = true };
        using var controller = new BrowserController(host);
        var opener = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var result = await controller.OpenPopupAsync(First, opener.TabId!, "file:///secret", default, "REJECT");
        Assert.False(result.Ok);
        Assert.Contains("only http", result.Error);
        Assert.Single(host.RejectedPopups);
    }

    [Fact]
    public async Task VisibilityFalse_ParksNativePage()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var result = await controller.ExecuteAsync(First, new BrowserCommandAction("visibility",
            BrowserJson.Element(new Dictionary<string, object?> { ["visible"] = false })) { TabId = tab.TabId }, default);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(tab.TabId, Assert.Single(host.Hidden));
    }

    [Fact]
    public async Task IdleSession_ClosesTabsAndPublishesEmptyStatus()
    {
        var time = new ManualTimeProvider();
        using var host = new TestHost();
        using var controller = new BrowserController(host, idleCloseTimeout: TimeSpan.FromMinutes(15), timeProvider: time);
        var statuses = new List<BrowserSessionStatus>();
        controller.StatusChanged += (_, e) =>
        {
            if (e.SessionId == First) statuses.Add(e.Status);
        };
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(tab.Ok, tab.Error);

        time.Advance(TimeSpan.FromMinutes(14));
        Assert.Single(host.Pages);

        time.Advance(TimeSpan.FromMinutes(1));
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
        Assert.Equal(tab.TabId, Assert.Single(host.Closed));
        Assert.Null(controller.GetStatus(First));
        Assert.True(statuses[^1].Tabs is null or { Count: 0 });
        Assert.Equal(BrowserSessionState.Idle, statuses[^1].State);
    }

    [Fact]
    public async Task BrowserActivity_PostponesIdleClose()
    {
        var time = new ManualTimeProvider();
        using var host = new TestHost();
        using var controller = new BrowserController(host, idleCloseTimeout: TimeSpan.FromMinutes(15), timeProvider: time);
        Assert.True((await controller.ExecuteAsync(First, Command("new_tab"), default)).Ok);

        time.Advance(TimeSpan.FromMinutes(10));
        Assert.True((await controller.ExecuteAsync(First, Command("tabs"), default)).Ok);
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Single(host.Pages);
        Assert.Empty(host.Closed);

        time.Advance(TimeSpan.FromMinutes(5));
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
    }

    [Fact]
    public async Task ActiveAgentSession_PostponesIdleClose()
    {
        var time = new ManualTimeProvider();
        var active = true;
        using var host = new TestHost();
        using var controller = new BrowserController(host, idleCloseTimeout: TimeSpan.FromMinutes(15),
            timeProvider: time, isSessionActive: _ => active);
        Assert.True((await controller.ExecuteAsync(First, Command("new_tab"), default)).Ok);

        time.Advance(TimeSpan.FromMinutes(20));
        Assert.Single(host.Pages);
        Assert.Empty(host.Closed);

        active = false;
        time.Advance(TimeSpan.FromMinutes(1));
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
    }

    [Fact]
    public async Task BusyBrowserAction_PostponesIdleClose()
    {
        var time = new ManualTimeProvider();
        using var host = new TestHost();
        using var controller = new BrowserController(host, idleCloseTimeout: TimeSpan.FromMinutes(15), timeProvider: time);
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SendHook = async (method, ct) =>
        {
            if (method != "Page.reload") return;
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        var pending = controller.ExecuteAsync(First, new BrowserCommandAction("reload", BrowserJson.Element(
            new Dictionary<string, object?> { ["waitUntil"] = "commit" })) { TabId = tab.TabId }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        time.Advance(TimeSpan.FromMinutes(16));
        Assert.Single(host.Pages);
        Assert.Empty(host.Closed);

        release.TrySetResult();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Ok, result.Error);
        time.Advance(TimeSpan.FromMinutes(15));
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
    }

    [Fact]
    public async Task CloseSession_ClosesTabsAndAllowsAFreshBrowserSession()
    {
        using var host = new TestHost();
        using var controller = new BrowserController(host);
        var tab = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(tab.Ok, tab.Error);

        Assert.True(await controller.CloseSessionAsync(First));
        Assert.Empty(host.Pages);
        Assert.Null(controller.GetStatus(First));

        var reopened = await controller.ExecuteAsync(First, Command("new_tab"), default);
        Assert.True(reopened.Ok, reopened.Error);
        Assert.NotEqual(tab.TabId, reopened.TabId);
        Assert.Single(host.Pages);
    }

    [Fact]
    public async Task IdleCloseTimeout_CanBeDisabledAndReenabled()
    {
        var time = new ManualTimeProvider();
        using var host = new TestHost();
        using var controller = new BrowserController(host, idleCloseTimeout: TimeSpan.FromMinutes(15), timeProvider: time);
        Assert.True((await controller.ExecuteAsync(First, Command("new_tab"), default)).Ok);

        controller.IdleCloseTimeout = null;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Single(host.Pages);

        controller.IdleCloseTimeout = TimeSpan.FromMinutes(15);
        time.Advance(TimeSpan.Zero);
        await host.CloseCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(host.Pages);
    }

    [Fact]
    public void JsonValues_AreWrittenWithoutReflection()
    {
        var value = BrowserJson.Element(new Dictionary<string, object?>
        {
            ["text"] = "\"</script>\n", ["items"] = new object?[] { 1, true, null, new Dictionary<string, object?> { ["x"] = 1.5 } },
        });
        Assert.Equal("\"</script>\n", value.GetProperty("text").GetString());
        Assert.Equal(1.5, value.GetProperty("items")[3].GetProperty("x").GetDouble());
        Assert.Throws<ArgumentException>(() => BrowserJson.Serialize(new object()));
    }

    private static BrowserCommandAction Command(string action, string? tab = null) =>
        new(action, BrowserJson.Element(new Dictionary<string, object?>())) { TabId = tab };

    private sealed class TestHost : IBrowserHost
    {
        private readonly Lock _sync = new();
        public Dictionary<string, TestPage> Pages { get; } = [];
        public Dictionary<string, SessionId> Owners { get; } = [];
        public List<string> Closed { get; } = [];
        public List<string> Hidden { get; } = [];
        public List<string> Shown { get; } = [];
        public Action<string>? Showing { get; set; }
        public List<(string TabId, string AdoptTargetId)> Adoptions { get; } = [];
        public bool FailCreation { get; set; }
        public bool FailRejection { get; init; }
        public bool RejectionTokenWasCanceled { get; private set; }
        public List<(SessionId Session, string Target)> RejectedPopups { get; } = [];
        public Func<string, CancellationToken, Task>? SendHook { get; set; }
        public TaskCompletionSource CloseCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event EventHandler<BrowserNewTabRequestedEventArgs>? NewTabRequested
        {
            add { }
            remove { }
        }
        public Task<IBrowserPage> CreatePageAsync(SessionId sessionId, string tabId, CancellationToken cancellationToken, string? adoptTargetId = null)
        {
            if (FailCreation) throw new InvalidOperationException("Native creation failed.");
            lock (_sync)
            {
                if (adoptTargetId is not null) Adoptions.Add((tabId, adoptTargetId));
                var page = new TestPage(tabId, this);
                Pages.Add(tabId, page);
                Owners.Add(tabId, sessionId);
                return Task.FromResult<IBrowserPage>(page);
            }
        }
        public Task ClosePageAsync(string tabId, CancellationToken cancellationToken)
        {
            lock (_sync) { Pages.Remove(tabId); Closed.Add(tabId); }
            CloseCompleted.TrySetResult();
            return Task.CompletedTask;
        }
        public Task RejectPopupAsync(SessionId sessionId, string targetId, CancellationToken cancellationToken)
        {
            RejectedPopups.Add((sessionId, targetId));
            RejectionTokenWasCanceled = cancellationToken.IsCancellationRequested;
            if (FailRejection) throw new OperationCanceledException("cleanup failed");
            return Task.CompletedTask;
        }
        public Task ShowPageAsync(string tabId, CancellationToken cancellationToken)
        {
            Shown.Add(tabId);
            Showing?.Invoke(tabId);
            return Task.CompletedTask;
        }
        public Task HidePageAsync(string tabId, CancellationToken cancellationToken)
        {
            Hidden.Add(tabId);
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class TestPage(string id, TestHost host) : IBrowserPage
    {
        public string Id { get; } = id;
        public event EventHandler<BrowserProtocolEvent>? ProtocolEvent;
        public void Raise(string method) => ProtocolEvent?.Invoke(this, new(method, BrowserJson.Element(new Dictionary<string, object?>())));
        public async Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken cancellationToken, string? sessionId = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (host.SendHook is { } hook) await hook(method, cancellationToken);
            return method switch
            {
                "Page.getFrameTree" => JsonDocument.Parse(
                    """{"frameTree":{"frame":{"id":"main","url":"about:blank"}}}""").RootElement.Clone(),
                "Page.createIsolatedWorld" => JsonDocument.Parse(
                    """{"executionContextId":1}""").RootElement.Clone(),
                "Runtime.evaluate" => JsonDocument.Parse(
                    """{"result":{"value":{"url":"about:blank","title":"New tab"}}}""").RootElement.Clone(),
                _ => BrowserJson.Element(new Dictionary<string, object?>()),
            };
        }
        public void Dispose() { }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly Lock _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync) return _now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_sync) _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            ManualTimer[] due;
            lock (_sync)
            {
                _now += amount;
                due = _timers.Where(timer => timer.Due <= _now).ToArray();
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._sync) Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._sync)
                {
                    Due = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
