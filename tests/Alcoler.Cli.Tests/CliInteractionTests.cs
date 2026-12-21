using System.Text.Json;
using Alcoler.Cli;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Tools;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliInteractionTests
{
    [Fact]
    public async Task CancelledApprovalReturnsImmediatelyAndLeavesOneReaderForTheNextPrompt()
    {
        using var source = new BlockingReader();
        using var input = new ConsoleInput(source);
        using var stop = new CancellationTokenSource();
        var handler = new InteractiveCliInteractionHandler(input, new StringWriter(), new AnsiStyle(false));
        var approval = handler.HandlePermissionAsync(PlanRequest(), stop.Token).AsTask();
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => approval.WaitAsync(TimeSpan.FromSeconds(5)));
            var line = input.ReadLineAsync(CancellationToken.None).AsTask();
            source.Line.SetResult("/status");
            Assert.Equal("/status", await line.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, source.ReadCount);
        }
        finally
        {
            source.Line.TrySetResult(null);
        }
    }

    private sealed class BlockingReader : TextReader
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string?> Line { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount;

        public override string? ReadLine()
        {
            Interlocked.Increment(ref ReadCount);
            Started.TrySetResult();
            return Line.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }
    }

    private static PermissionRequest PlanRequest() => new(
        StrongId.NewInteractionId(), StrongId.NewSessionId(), "ExitPlanMode",
        JsonSerializer.SerializeToElement(new { plan = new string('a', 600) + "final step" }),
        RiskLevel.Medium, "approval", AllowsFeedback: true);

    [Fact]
    public async Task DenyingHeadlessPlanDoesNotSubmitFeedbackAsUserInput()
    {
        var output = new StringWriter();
        var decision = await new HeadlessCliInteractionHandler(output).HandlePermissionAsync(PlanRequest(), default);
        Assert.Equal(PermissionOutcome.Denied, decision.Outcome);
        Assert.Null(decision.Feedback);
        Assert.DoesNotContain("yolo", output.ToString());
    }

    [Fact]
    public async Task ApprovalShowsCompletePlanBeforeAsking()
    {
        var output = new StringWriter();
        var handler = new InteractiveCliInteractionHandler(new StringReader("yes\n"), output, new AnsiStyle(false));
        var decision = await handler.HandlePermissionAsync(PlanRequest(), default);
        Assert.Equal(PermissionOutcome.Allowed, decision.Outcome);
        Assert.Contains("final step", output.ToString().Split("Allow?")[0]);
    }

    [Fact]
    public async Task MultiSelectSkipsBlankAndEofWithoutInventingAnswers()
    {
        var handler = new InteractiveCliInteractionHandler(new StringReader("2, 1\n\n"), new StringWriter(), new AnsiStyle(false));
        var options = new InteractionOption[] { new("one"), new("two") };
        var answer = await handler.HandleInteractionAsync(new InteractionRequest(StrongId.NewInteractionId(), "choose",
            [new("first", "Which?", options, true), new("second", "Skipped?", options), new("third", "EOF?", options)]), default);
        Assert.Equal("two, one", Assert.Single(answer.Answers).Value);
        Assert.Equal("two, one", answer.Answers["first"]);
    }
}
