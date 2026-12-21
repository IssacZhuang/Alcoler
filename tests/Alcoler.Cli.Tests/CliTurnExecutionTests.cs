using Alcoler.Adapters.Models;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Sessions;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliTurnExecutionTests : IDisposable
{
    private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory("alcoler-cli-turn-");

    public void Dispose() => _workspace.Delete(recursive: true);

    [Fact]
    public async Task MissingModel_ReportsFailureEvenWithoutATurnStartedEvent()
    {
        await using var runtime = await RuntimeHost.BuildRuntimeAsync(new WorkbenchConfig([]), default,
            dataPaths: new AlcolerDataPaths(_workspace.FullName));
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspace.FullName), default);
        using var projection = runtime.Subscribe(session.Id);
        var output = new StringWriter();
        var result = await CliTurnRunner.RunTurnAsync(runtime, projection, new CliTurnRequest(session.Id, "hello"),
            new JsonTurnRenderer(output), new HeadlessCliInteractionHandler(TextWriter.Null))
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TurnOutcome.Failed, result.Outcome);
        Assert.Contains("No model configured", result.Error);
        Assert.Contains("No model configured", output.ToString());
    }

    [Fact]
    public async Task SlowTerminal_ReceivesAllDeltasAndTheCommittedMessageOnce()
    {
        const int chunks = 1024;
        var model = new SequencedChatModel([new ScriptStep.Events(
            [.. Enumerable.Repeat<ModelStreamEvent>(new ModelTextDelta("x"), chunks),
                new ModelTextDelta("done"), new ModelStreamFinished(ModelFinishReason.Stop)])]);
        await using var runtime = await RuntimeHost.BuildRuntimeAsync(new WorkbenchConfig([]), default,
            dataPaths: new AlcolerDataPaths(_workspace.FullName));
        runtime.ApplyProviderConfiguration([new ScriptedModelProvider(model)],
            new ModelSelection(model.Descriptor.ProviderId, model.Descriptor.ModelId));
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspace.FullName), default);
        using var projection = runtime.Subscribe(session.Id);
        var output = new SlowWriter();
        var result = await CliTurnRunner.RunTurnAsync(runtime, projection, new CliTurnRequest(session.Id, "stream"),
            new TerminalTurnRenderer(output, TextWriter.Null, new AnsiStyle(false)),
            new HeadlessCliInteractionHandler(TextWriter.Null)).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Equal(new string('x', chunks) + "done", result.FinalText);
        Assert.Equal(result.FinalText, output.ToString().TrimEnd());
    }

    private sealed class SlowWriter : StringWriter
    {
        public override void Write(string? value)
        {
            if (GetStringBuilder().Length == 0)
                Thread.Sleep(150);
            base.Write(value);
        }
    }
}
