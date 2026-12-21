using System.Runtime.CompilerServices;
using System.Text.Json;
using Alcoler;
using Alcoler.Adapters.Models;
using Alcoler.Adapters.Storage;
using Alcoler.Adapters.Tools;
using Alcoler.Cli;
using Alcoler.Cli.Commands;
using Alcoler.Cli.Rendering;
using Alcoler.Contracts.Conversation;
using Alcoler.Contracts.Projections;
using Alcoler.Contracts.Events;
using Alcoler.Contracts.Identifiers;
using Alcoler.Contracts.Models;
using Alcoler.Contracts.Permissions;
using Alcoler.Contracts.Sessions;
using Alcoler.Contracts.Tools;
using Alcoler.Kernel.Runtime;
using Alcoler.Kernel.Tools;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliEndToEndTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "alcoler-cli-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspaceDir;
    private readonly AlcolerDataPaths _dataPaths;

    public CliEndToEndTests()
    {
        _workspaceDir = Path.Combine(_tempRoot, "workspace");
        Directory.CreateDirectory(_workspaceDir);
        _dataPaths = new AlcolerDataPaths(Path.Combine(_tempRoot, "data"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private async Task<AgentRuntime> CreateRuntimeAsync(IChatModel model, params ITool[] extraTools)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dataPaths.DatabasePath)!);
        Directory.CreateDirectory(_dataPaths.ArtifactsPath);
        Directory.CreateDirectory(_dataPaths.ExecPath);
        Directory.CreateDirectory(_dataPaths.PlansPath);

        var store = new SqliteSessionStore(_dataPaths.DatabasePath);
        await store.InitializeAsync(CancellationToken.None);
        var artifacts = new FileArtifactStore(_dataPaths.ArtifactsPath);

        List<ITool> tools =
        [
            .. DefaultToolSet.Create(),
            new AskUserQuestionTool(),
            .. extraTools,
        ];

        return new AgentRuntime(new AgentRuntimeOptions
        {
            Store = store,
            OwnsStore = true,
            Artifacts = artifacts,
            Providers = [new SingleModelProvider(model)],
            Tools = tools,
            WorkspaceFactory = root => new WorkspaceToolEnvironment(root, artifacts),
            DefaultModel = new ModelSelection(model.Descriptor.ProviderId, model.Descriptor.ModelId),
            SessionTitleGenerationEnabled = false,
            PlanFileStore = new FilePlanFileStore(_dataPaths.PlansPath),
            SubagentOutputRoot = _dataPaths.ExecPath,
            ToolOutputRoot = _dataPaths.ExecPath,
        });
    }

    private static WorkbenchConfig TestConfig(IChatModel model) => new(
        Providers:
        [
            new WorkbenchProviderConfig(
                Kind: "openai-compatible",
                BaseUrl: "https://example.invalid/v1",
                ApiKey: "test-key",
                Id: model.Descriptor.ProviderId,
                Name: "Scripted",
                Models: [new WorkbenchModelConfig(model.Descriptor.ModelId)]),
        ],
        DefaultModel: new WorkbenchDefaultModelConfig(model.Descriptor.ProviderId, model.Descriptor.ModelId));

    private static ScriptStep TextResponse(params string[] chunks)
    {
        List<ModelStreamEvent> events = [new ModelStreamStarted(), new ModelTextStarted()];
        foreach (var chunk in chunks)
            events.Add(new ModelTextDelta(chunk));
        events.Add(new ModelTextEnded());
        events.Add(new ModelStreamFinished(ModelFinishReason.Stop, new TokenUsage(InputTokens: 120, OutputTokens: 15)));
        return new ScriptStep.Events([.. events]);
    }

    [Fact]
    public async Task HeadlessTextMode_StreamsOnceWithoutDuplication()
    {
        var model = new SequencedChatModel([TextResponse("Hello", " from ", "Alcoler CLI!")]);
        await using var runtime = await CreateRuntimeAsync(model);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var env = new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = stdout,
            Stderr = stderr,
            CurrentDirectory = _workspaceDir,
        };
        var options = CliArgs.Parse(["-p", "Say hello", "--no-color"]).Options!;

        var exitCode = await RunCommand.ExecuteAsync(
            runtime, TestConfig(model), options, _workspaceDir, env, new AnsiStyle(false), isHeadlessRun: true, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("Hello from Alcoler CLI!", stdout.ToString().Trim());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task HeadlessJsonAndJsonlModes_EmitStructuredOutputWithToolCalls()
    {
        var targetFile = Path.Combine(_workspaceDir, "hello.txt");
        var toolInput = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = targetFile, content = "hi\n" })).RootElement.Clone();
        var callId = new ToolCallId("call_write_1");

        var model = new SequencedChatModel(
        [
            new ScriptStep.Events(
                new ModelStreamStarted(),
                new ModelToolCallReady(new ToolCall(callId, "Write", toolInput)),
                new ModelStreamFinished(ModelFinishReason.ToolCalls, new TokenUsage(100, 20))),
            TextResponse("Wrote hello.txt."),
        ]);

        await using var runtime = await CreateRuntimeAsync(model);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var env = new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = stdout,
            Stderr = stderr,
            CurrentDirectory = _workspaceDir,
        };

        var jsonOpts = CliArgs.Parse(["-p", "Create hello.txt", "--output-format", "json"]).Options!;
        var exitCode = await RunCommand.ExecuteAsync(
            runtime, TestConfig(model), jsonOpts, _workspaceDir, env, new AnsiStyle(false), isHeadlessRun: true, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(File.Exists(targetFile));
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal("completed", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("Wrote hello.txt.", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("toolCalls").GetArrayLength());
        Assert.Equal("Write", doc.RootElement.GetProperty("toolCalls")[0].GetProperty("tool").GetString());

        // Also verify JSONL streaming format on a second run.
        var model2 = new SequencedChatModel([TextResponse("Line ", "two")]);
        await using var runtime2 = await CreateRuntimeAsync(model2);
        var jsonlOut = new StringWriter();
        var env2 = new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = jsonlOut,
            Stderr = new StringWriter(),
            CurrentDirectory = _workspaceDir,
        };
        var jsonlOpts = CliArgs.Parse(["-p", "Say two", "--output-format", "jsonl"]).Options!;
        var exitCode2 = await RunCommand.ExecuteAsync(
            runtime2, TestConfig(model2), jsonlOpts, _workspaceDir, env2, new AnsiStyle(false), isHeadlessRun: true, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, exitCode2);
        var lines = jsonlOut.ToString().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var types = lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("type").GetString()).ToList();
        Assert.Contains("session", types);
        Assert.Contains("text_delta", types);
        Assert.Contains("assistant_message", types);
        Assert.Contains("turn_complete", types);
    }

    [Fact]
    public async Task PermissionPrompt_InteractiveAllowsAndHeadlessDeniesSafely()
    {
        var allowedFile = Path.Combine(_workspaceDir, "approved.txt");
        var toolInput = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = allowedFile, content = "ok" })).RootElement.Clone();

        // Build mode requires user confirmation for Write.
        var model = new SequencedChatModel(
        [
            new ScriptStep.Events(
                new ModelStreamStarted(),
                new ModelToolCallReady(new ToolCall(new ToolCallId("call_1"), "Write", toolInput)),
                new ModelStreamFinished(ModelFinishReason.ToolCalls)),
            TextResponse("Done after approval."),
        ]);
        await using var runtime = await CreateRuntimeAsync(model);
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir, PermissionMode: PermissionMode.Build), CancellationToken.None);
        using var projection = runtime.Subscribe(session.Id);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handler = new InteractiveCliInteractionHandler(new StringReader("y\n"), stdout, new AnsiStyle(false));
        var renderer = new TerminalTurnRenderer(stdout, stderr, new AnsiStyle(false));

        var result = await CliTurnRunner.RunTurnAsync(
            runtime, projection, new CliTurnRequest(session.Id, "Write approved.txt"), renderer, handler);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.True(File.Exists(allowedFile));
        Assert.Contains("Permission required: Write", stdout.ToString());

        // In headless mode under Build permission mode, Write must be automatically denied without hanging.
        var deniedFile = Path.Combine(_workspaceDir, "denied.txt");
        var deniedInput = JsonDocument.Parse(JsonSerializer.Serialize(new { file_path = deniedFile, content = "nope" })).RootElement.Clone();
        var model2 = new SequencedChatModel(
        [
            new ScriptStep.Events(
                new ModelStreamStarted(),
                new ModelToolCallReady(new ToolCall(new ToolCallId("call_2"), "Write", deniedInput)),
                new ModelStreamFinished(ModelFinishReason.ToolCalls)),
            TextResponse("Permission was denied."),
        ]);
        await using var runtime2 = await CreateRuntimeAsync(model2);
        var session2 = await runtime2.CreateSessionAsync(new SessionOptions(_workspaceDir, PermissionMode: PermissionMode.Build), CancellationToken.None);
        using var projection2 = runtime2.Subscribe(session2.Id);
        var headlessErr = new StringWriter();
        var headlessResult = await CliTurnRunner.RunTurnAsync(
            runtime2,
            projection2,
            new CliTurnRequest(session2.Id, "Write denied.txt"),
            new TerminalTurnRenderer(new StringWriter(), headlessErr, new AnsiStyle(false)),
            new HeadlessCliInteractionHandler(headlessErr));

        Assert.Equal(TurnOutcome.Completed, headlessResult.Outcome);
        Assert.False(File.Exists(deniedFile));
        Assert.Contains("non-interactive mode; denying", headlessErr.ToString());
    }

    [Fact]
    public async Task AskUserQuestion_InteractiveAnswersSelectedOption()
    {
        var askInput = JsonDocument.Parse("""
            {
              "questions": [
                {
                  "header": "Database",
                  "question": "Which database?",
                  "options": [
                    { "label": "SQLite", "description": "Embedded" },
                    { "label": "Postgres", "description": "Server" }
                  ],
                  "multiSelect": false
                }
              ]
            }
            """).RootElement.Clone();

        var model = new SequencedChatModel(
        [
            new ScriptStep.Events(
                new ModelStreamStarted(),
                new ModelToolCallReady(new ToolCall(new ToolCallId("call_ask"), "AskUserQuestion", askInput)),
                new ModelStreamFinished(ModelFinishReason.ToolCalls)),
            TextResponse("Using Postgres."),
        ]);
        await using var runtime = await CreateRuntimeAsync(model);
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir, PermissionMode: PermissionMode.Yolo), CancellationToken.None);
        using var projection = runtime.Subscribe(session.Id);
        var stdout = new StringWriter();
        var handler = new InteractiveCliInteractionHandler(new StringReader("2\n"), stdout, new AnsiStyle(false));
        var renderer = new TerminalTurnRenderer(stdout, new StringWriter(), new AnsiStyle(false));

        var result = await CliTurnRunner.RunTurnAsync(
            runtime, projection, new CliTurnRequest(session.Id, "Choose db"), renderer, handler);

        Assert.Equal(TurnOutcome.Completed, result.Outcome);
        Assert.Contains("Which database?", stdout.ToString());
        var question = Assert.Single(projection.Snapshot().Rows.OfType<ToolCallRow>());
        var response = Assert.Single(question.Output!.OfType<ToolResultText>());
        Assert.Contains("Postgres", response.Text);
        Assert.Contains("Using Postgres.", result.FinalText);
    }

    [Fact]
    public async Task EmptyPipe_DoesNotCreateOrModifySessions()
    {
        var model = new SequencedChatModel([]);
        await using var runtime = await CreateRuntimeAsync(model);
        var existing = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir,
            PermissionMode: PermissionMode.Build), CancellationToken.None);
        var env = new CliEnvironment
        {
            Input = new StringReader("  \n"), IsInputRedirected = true,
            Stdout = new StringWriter(), Stderr = new StringWriter(),
        };
        foreach (var args in new string[][] { [], ["-r", existing.Id.Value, "--mode", "yolo"] })
        {
            var code = await RunCommand.ExecuteAsync(runtime, TestConfig(model), CliArgs.Parse(args).Options!,
                _workspaceDir, env, new AnsiStyle(false), true, CancellationToken.None);
            Assert.Equal(CliExitCodes.InvalidArguments, code);
        }
        var original = Assert.Single(await runtime.ListSessionsAsync(_workspaceDir, 10, CancellationToken.None));
        Assert.Equal(PermissionMode.Build, original.PermissionMode);
    }

    [Fact]
    public async Task PurgeArchived_DefaultsToWorkspaceAndAllIsExplicit()
    {
        await using var runtime = await CreateRuntimeAsync(new SequencedChatModel([]));
        var other = Directory.CreateDirectory(Path.Combine(_tempRoot, "other")).FullName;
        foreach (var path in new[] { _workspaceDir, other })
        {
            var session = await runtime.CreateSessionAsync(new SessionOptions(path), CancellationToken.None);
            await runtime.SetSessionArchivedAsync(session.Id, true, CancellationToken.None);
        }

        async Task Purge(params string[] args) =>
            Assert.Equal(0, await SessionsCommand.ExecuteAsync(runtime,
                CliArgs.Parse(["sessions", "purge-archived", .. args]).Options!, _workspaceDir,
                new StringWriter(), new StringWriter(), new AnsiStyle(false), CancellationToken.None));

        await Purge();
        var remaining = await runtime.ListSessionsAsync(null, 10, SessionListKind.Archived, CancellationToken.None);
        Assert.Equal(other, Assert.Single(remaining).WorkspaceRoot);
        await Purge("--all");
        Assert.Empty(await runtime.ListSessionsAsync(null, 10, SessionListKind.Archived, CancellationToken.None));
    }

    [Fact]
    public async Task Repl_SlashCommandsAndMultiTurnSessionSwitching_Work()
    {
        var model = new SequencedChatModel(
        [
            TextResponse("First reply"),
            TextResponse("Second reply"),
        ]);
        await using var runtime = await CreateRuntimeAsync(model);
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir, PermissionMode: PermissionMode.Yolo), CancellationToken.None);

        var script = string.Join('\n',
        [
            "/status",
            "/mode edit",
            "/plan on",
            "/rename CLI Test Session",
            "hello \\",
            "world",
            "/new",
            "second turn",
            "/sessions",
            "/exit",
        ]) + "\n";

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var repl = new CliRepl(runtime, TestConfig(model), new StringReader(script), stdout, stderr, new AnsiStyle(false));
        var code = await repl.RunAsync(session, resumed: false, CancellationToken.None);

        Assert.Equal(CliExitCodes.Success, code);
        var text = stdout.ToString();
        Assert.Contains("Permission mode set to edit.", text);
        Assert.Contains("Plan mode enabled.", text);
        Assert.Contains("Session renamed to 'CLI Test Session'.", text);
        Assert.Contains("First reply", text);
        Assert.Contains("Second reply", text);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Null(runtime.TryObserve(session.Id));
        var restored = await runtime.ResumeSessionAsync(session.Id, CancellationToken.None);
        Assert.Equal(session.Id, restored.Id);
    }

    [Fact]
    public async Task SessionsCommand_ListsArchivesRenamesDeletesAndContinues()
    {
        var model = new SequencedChatModel([TextResponse("ok")]);
        await using var runtime = await CreateRuntimeAsync(model);
        var s1 = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir, Title: "Alpha"), CancellationToken.None);
        var s2 = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir, Title: "Beta"), CancellationToken.None);

        var listOut = new StringWriter();
        var listCode = await SessionsCommand.ExecuteAsync(
            runtime,
            CliArgs.Parse(["sessions", "list", "--json"]).Options!,
            _workspaceDir,
            listOut,
            new StringWriter(),
            new AnsiStyle(false),
            CancellationToken.None);
        Assert.Equal(CliExitCodes.Success, listCode);
        using (var doc = JsonDocument.Parse(listOut.ToString()))
        {
            Assert.Equal(2, doc.RootElement.GetArrayLength());
        }

        // Prefix match resume works.
        var candidates = await runtime.ListSessionsAsync(_workspaceDir, 10, CancellationToken.None);
        var resolved = await SessionService.ResolveSessionSummaryAsync(
            runtime, SessionService.ShortId(s1.Id, candidates), includeArchived: false, CancellationToken.None);
        Assert.Equal(s1.Id, resolved.Id);

        // Archive, rename, and purge archived sessions.
        Assert.Equal(CliExitCodes.Success, await SessionsCommand.ExecuteAsync(
            runtime, CliArgs.Parse(["sessions", "archive", s1.Id.Value]).Options!, _workspaceDir, new StringWriter(), new StringWriter(), new AnsiStyle(false), CancellationToken.None));
        Assert.Equal(CliExitCodes.Success, await SessionsCommand.ExecuteAsync(
            runtime, CliArgs.Parse(["sessions", "rename", s2.Id.Value, "Beta Renamed"]).Options!, _workspaceDir, new StringWriter(), new StringWriter(), new AnsiStyle(false), CancellationToken.None));

        var activeBeforePurge = await runtime.ListSessionsAsync(_workspaceDir, 10, SessionListKind.Active, CancellationToken.None);
        var archivedBeforePurge = await runtime.ListSessionsAsync(_workspaceDir, 10, SessionListKind.Archived, CancellationToken.None);
        Assert.Single(activeBeforePurge);
        Assert.Equal("Beta Renamed", activeBeforePurge[0].Title);
        Assert.Single(archivedBeforePurge);
        Assert.Equal(s1.Id, archivedBeforePurge[0].Id);

        Assert.Equal(CliExitCodes.Success, await SessionsCommand.ExecuteAsync(
            runtime, CliArgs.Parse(["sessions", "purge-archived"]).Options!, _workspaceDir, new StringWriter(), new StringWriter(), new AnsiStyle(false), CancellationToken.None));
        var archivedAfterPurge = await runtime.ListSessionsAsync(_workspaceDir, 10, SessionListKind.Archived, CancellationToken.None);
        Assert.Empty(archivedAfterPurge);
    }

    [Fact]
    public async Task FailedTurn_ReturnsErrorExitCode()
    {
        var model = new SequencedChatModel(
        [
            new ScriptStep.Fail(new ModelFailure(ModelFailureKind.AuthenticationFailed, "Invalid API key")),
        ]);
        await using var runtime = await CreateRuntimeAsync(model);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var env = new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = stdout,
            Stderr = stderr,
            CurrentDirectory = _workspaceDir,
        };
        var options = CliArgs.Parse(["-p", "Trigger failure", "--no-color"]).Options!;

        var exitCode = await RunCommand.ExecuteAsync(
            runtime, TestConfig(model), options, _workspaceDir, env, new AnsiStyle(false), isHeadlessRun: true, CancellationToken.None);

        Assert.Equal(CliExitCodes.Error, exitCode);
        Assert.Contains("Invalid API key", stderr.ToString());
    }

    [Fact]
    public async Task InterruptToken_CancelsActiveTurnGracefully()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowModel = new SlowBlockingChatModel(started);
        await using var runtime = await CreateRuntimeAsync(slowModel);
        var session = await runtime.CreateSessionAsync(new SessionOptions(_workspaceDir), CancellationToken.None);
        using var projection = runtime.Subscribe(session.Id);

        using var interruptCts = new CancellationTokenSource();
        var turnTask = CliTurnRunner.RunTurnAsync(
            runtime,
            projection,
            new CliTurnRequest(session.Id, "Hang until interrupted"),
            new TerminalTurnRenderer(new StringWriter(), new StringWriter(), new AnsiStyle(false)),
            new HeadlessCliInteractionHandler(new StringWriter()),
            interruptToken: interruptCts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        interruptCts.Cancel();
        var result = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TurnOutcome.Cancelled, result.Outcome);
    }

    [Fact]
    public async Task CliApp_HelpVersionModelsAuthAndInvalidArgs_Work()
    {
        var configPath = Path.Combine(_tempRoot, "config.json");
        TestConfig(new SequencedChatModel([])).Save(configPath);

        var helpOut = new StringWriter();
        var helpCode = await CliApp.RunAsync(["--help"], new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = helpOut,
            Stderr = new StringWriter(),
            CurrentDirectory = _workspaceDir,
        });
        Assert.Equal(CliExitCodes.Success, helpCode);
        Assert.Contains("alcoler", helpOut.ToString());

        var verOut = new StringWriter();
        var verCode = await CliApp.RunAsync(["--version"], new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = verOut,
            Stderr = new StringWriter(),
            CurrentDirectory = _workspaceDir,
        });
        Assert.Equal(CliExitCodes.Success, verCode);
        Assert.Contains("Alcoler.Cli", verOut.ToString());

        var modelsOut = new StringWriter();
        var modelsCode = await CliApp.RunAsync(["models", "--json", "--config", configPath], new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = modelsOut,
            Stderr = new StringWriter(),
            CurrentDirectory = _workspaceDir,
        });
        Assert.Equal(CliExitCodes.Success, modelsCode);
        using (var doc = JsonDocument.Parse(modelsOut.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetArrayLength());
            Assert.Equal("scripted-model", doc.RootElement[0].GetProperty("modelId").GetString());
        }

        var authOut = new StringWriter();
        var authCode = await CliApp.RunAsync(["auth", "status", "--json", "--data-dir", _dataPaths.Root], new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = authOut,
            Stderr = new StringWriter(),
            CurrentDirectory = _workspaceDir,
        });
        Assert.Equal(CliExitCodes.Success, authCode);
        using (var doc = JsonDocument.Parse(authOut.ToString()))
        {
            Assert.False(doc.RootElement.GetProperty("signedIn").GetBoolean());
        }

        var invalidErr = new StringWriter();
        var invalidCode = await CliApp.RunAsync(["--does-not-exist"], new CliEnvironment
        {
            Input = new StringReader(string.Empty),
            Stdout = new StringWriter(),
            Stderr = invalidErr,
            CurrentDirectory = _workspaceDir,
        });
        Assert.Equal(CliExitCodes.InvalidArguments, invalidCode);
        Assert.Contains("Unknown option", invalidErr.ToString());
    }

    private sealed class SingleModelProvider(IChatModel model) : IModelProvider
    {
        public string Kind => model.Descriptor.ProviderId;

        public string Id => model.Descriptor.ProviderId;

        public ValueTask<IChatModel> BindAsync(ModelSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult(model);
    }

    private sealed class SlowBlockingChatModel(TaskCompletionSource started) : IChatModel
    {
        public ModelDescriptor Descriptor { get; } = new(
            "scripted",
            "slow-model",
            "Slow Model",
            new ModelProperties(200_000, 32_768));

        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
            ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new ModelStreamStarted();
            yield return new ModelTextStarted();
            yield return new ModelTextDelta("Working...");
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
