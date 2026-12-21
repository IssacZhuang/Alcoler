using Alcoler.Contracts.Permissions;

namespace Alcoler.Cli;

public static class CliArgs
{
    public static CliParseResult Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return CliParseResult.Ok(new CliOptions());

        var index = 0;
        var command = CliCommandKind.Run;
        string? helpTopic = null;

        if (!args[0].StartsWith('-'))
        {
            switch (args[0].ToLowerInvariant())
            {
                case "sessions":
                    command = CliCommandKind.Sessions;
                    index = 1;
                    break;
                case "models":
                    command = CliCommandKind.Models;
                    index = 1;
                    break;
                case "auth":
                    command = CliCommandKind.Auth;
                    index = 1;
                    break;
                case "help":
                    command = CliCommandKind.Help;
                    helpTopic = args.Count > 1 ? args[1].ToLowerInvariant() : null;
                    return CliParseResult.Ok(new CliOptions { Command = command, HelpTopic = helpTopic });
            }
        }

        string? prompt = null;
        string? workspaceRoot = null;
        string? resumeSessionId = null;
        var continueLatest = false;
        string? modelSpec = null;
        string? reasoningLevel = null;
        PermissionMode? permissionMode = null;
        var planEnabled = false;
        List<string> workflows = [];
        var outputFormat = CliOutputFormat.Text;
        string? configPath = null;
        string? dataDirectory = null;
        var disableBrowser = false;
        var disableMcp = false;
        var noColor = false;
        var showReasoning = false;
        var verbose = false;
        var allWorkspaces = false;
        var archived = false;
        var limit = 20;
        var jsonOutput = false;
        List<string> positionals = [];
        var literalOnly = false;

        while (index < args.Count)
        {
            var token = args[index++];
            if (!literalOnly && token == "--")
            {
                literalOnly = true;
                continue;
            }

            if (literalOnly || !token.StartsWith('-') || token == "-")
            {
                positionals.Add(token);
                continue;
            }

            string flag;
            string? inlineValue = null;
            var equals = token.IndexOf('=');
            if (token.StartsWith("--", StringComparison.Ordinal) && equals > 2)
            {
                flag = token[..equals];
                inlineValue = token[(equals + 1)..];
            }
            else
            {
                flag = token;
            }

            switch (flag)
            {
                case "-h":
                case "--help":
                    return CliParseResult.Ok(new CliOptions
                    {
                        Command = CliCommandKind.Help,
                        HelpTopic = command == CliCommandKind.Run ? null : command.ToString().ToLowerInvariant(),
                    });
                case "-v":
                case "--version":
                    return CliParseResult.Ok(new CliOptions { Command = CliCommandKind.Version });
                case "-p":
                case "--prompt":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var promptValue, out var promptErr))
                        return CliParseResult.Fail(promptErr);
                    prompt = promptValue;
                    break;
                case "-C":
                case "--cwd":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var cwdValue, out var cwdErr))
                        return CliParseResult.Fail(cwdErr);
                    workspaceRoot = cwdValue;
                    break;
                case "-r":
                case "--resume":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var resumeValue, out var resumeErr))
                        return CliParseResult.Fail(resumeErr);
                    resumeSessionId = resumeValue;
                    break;
                case "-c":
                case "--continue":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    continueLatest = true;
                    break;
                case "-m":
                case "--model":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var modelValue, out var modelErr))
                        return CliParseResult.Fail(modelErr);
                    modelSpec = modelValue;
                    break;
                case "--reasoning":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var reasoningValue, out var reasoningErr))
                        return CliParseResult.Fail(reasoningErr);
                    reasoningLevel = reasoningValue;
                    break;
                case "--mode":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var modeValue, out var modeErr))
                        return CliParseResult.Fail(modeErr);
                    if (!TryParsePermissionMode(modeValue, out var parsedMode))
                        return CliParseResult.Fail($"Invalid permission mode '{modeValue}'. Expected one of: yolo, edit, build.");
                    permissionMode = parsedMode;
                    break;
                case "--plan":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    planEnabled = true;
                    break;
                case "--workflow":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var wfValue, out var wfErr))
                        return CliParseResult.Fail(wfErr);
                    if (!string.IsNullOrWhiteSpace(wfValue))
                        workflows.Add(wfValue.Trim());
                    break;
                case "--output-format":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var formatValue, out var formatErr))
                        return CliParseResult.Fail(formatErr);
                    if (!TryParseOutputFormat(formatValue, out outputFormat))
                        return CliParseResult.Fail($"Invalid output format '{formatValue}'. Expected one of: text, json, jsonl.");
                    break;
                case "--config":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var configValue, out var configErr))
                        return CliParseResult.Fail(configErr);
                    configPath = configValue;
                    break;
                case "--data-dir":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var dataDirValue, out var dataDirErr))
                        return CliParseResult.Fail(dataDirErr);
                    dataDirectory = dataDirValue;
                    break;
                case "--no-browser":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    disableBrowser = true;
                    break;
                case "--no-mcp":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    disableMcp = true;
                    break;
                case "--no-color":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    noColor = true;
                    break;
                case "--show-reasoning":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    showReasoning = true;
                    break;
                case "--verbose":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    verbose = true;
                    break;
                case "--all":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    allWorkspaces = true;
                    break;
                case "--archived":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    archived = true;
                    break;
                case "--limit":
                    if (!TryConsumeValue(args, ref index, flag, inlineValue, out var limitValue, out var limitErr))
                        return CliParseResult.Fail(limitErr);
                    if (!int.TryParse(limitValue, out limit) || limit <= 0)
                        return CliParseResult.Fail($"Invalid --limit value '{limitValue}'. Expected a positive integer.");
                    break;
                case "--json":
                    if (inlineValue is not null)
                        return CliParseResult.Fail($"Option '{flag}' does not take a value.");
                    jsonOutput = true;
                    break;
                default:
                    return CliParseResult.Fail($"Unknown option '{flag}'. Run with --help to see available options.");
            }
        }

        if (command == CliCommandKind.Run)
        {
            if (continueLatest && !string.IsNullOrWhiteSpace(resumeSessionId))
                return CliParseResult.Fail("Cannot combine --continue with --resume.");

            if (positionals.Count > 0)
            {
                if (prompt is not null)
                    return CliParseResult.Fail("Cannot provide both --prompt and positional prompt arguments.");
                prompt = string.Join(' ', positionals);
            }

            return CliParseResult.Ok(new CliOptions
            {
                Command = CliCommandKind.Run,
                Prompt = prompt,
                WorkspaceRoot = workspaceRoot,
                ResumeSessionId = resumeSessionId,
                ContinueLatest = continueLatest,
                ModelSpec = modelSpec,
                ReasoningLevel = reasoningLevel,
                PermissionMode = permissionMode,
                PlanEnabled = planEnabled,
                Workflows = workflows,
                OutputFormat = outputFormat,
                ConfigPath = configPath,
                DataDirectory = dataDirectory,
                DisableBrowser = disableBrowser,
                DisableMcp = disableMcp,
                NoColor = noColor,
                ShowReasoning = showReasoning,
                Verbose = verbose,
            });
        }

        if (command == CliCommandKind.Sessions)
        {
            return ParseSessions(
                positionals, workspaceRoot, configPath, dataDirectory, noColor, allWorkspaces, archived, limit, jsonOutput);
        }

        if (command == CliCommandKind.Models)
        {
            if (positionals.Count > 0)
                return CliParseResult.Fail($"Unexpected argument '{positionals[0]}' for 'models'.");
            return CliParseResult.Ok(new CliOptions
            {
                Command = CliCommandKind.Models,
                ConfigPath = configPath,
                DataDirectory = dataDirectory,
                NoColor = noColor,
                JsonOutput = jsonOutput,
            });
        }

        if (command == CliCommandKind.Auth)
        {
            return ParseAuth(positionals, configPath, dataDirectory, noColor, jsonOutput);
        }

        return CliParseResult.Fail("Unsupported command.");
    }

    private static CliParseResult ParseSessions(
        List<string> positionals,
        string? workspaceRoot,
        string? configPath,
        string? dataDirectory,
        bool noColor,
        bool allWorkspaces,
        bool archived,
        int limit,
        bool jsonOutput)
    {
        var action = SessionsSubcommand.List;
        string? targetId = null;
        string? renameTitle = null;

        if (positionals.Count > 0)
        {
            switch (positionals[0].ToLowerInvariant())
            {
                case "list":
                    action = SessionsSubcommand.List;
                    if (positionals.Count > 1)
                        return CliParseResult.Fail($"Unexpected argument '{positionals[1]}' for 'sessions list'.");
                    break;
                case "archive":
                    action = SessionsSubcommand.Archive;
                    if (positionals.Count != 2)
                        return CliParseResult.Fail("Usage: alcoler sessions archive <session-id>");
                    targetId = positionals[1];
                    break;
                case "unarchive":
                    action = SessionsSubcommand.Unarchive;
                    if (positionals.Count != 2)
                        return CliParseResult.Fail("Usage: alcoler sessions unarchive <session-id>");
                    targetId = positionals[1];
                    break;
                case "purge-archived":
                    action = SessionsSubcommand.PurgeArchived;
                    if (allWorkspaces && workspaceRoot is not null)
                        return CliParseResult.Fail("Cannot combine --all and --cwd for purge-archived.");
                    if (positionals.Count != 1)
                        return CliParseResult.Fail("Usage: alcoler sessions purge-archived");
                    break;
                case "rename":
                    action = SessionsSubcommand.Rename;
                    if (positionals.Count < 3)
                        return CliParseResult.Fail("Usage: alcoler sessions rename <session-id> <title>");
                    targetId = positionals[1];
                    renameTitle = string.Join(' ', positionals.Skip(2));
                    break;
                default:
                    return CliParseResult.Fail($"Unknown sessions action '{positionals[0]}'. Expected: list, archive, unarchive, purge-archived, rename.");
            }
        }

        return CliParseResult.Ok(new CliOptions
        {
            Command = CliCommandKind.Sessions,
            SessionsAction = action,
            TargetSessionId = targetId,
            RenameTitle = renameTitle,
            WorkspaceRoot = workspaceRoot,
            ConfigPath = configPath,
            DataDirectory = dataDirectory,
            NoColor = noColor,
            AllWorkspaces = allWorkspaces,
            Archived = archived,
            Limit = limit,
            JsonOutput = jsonOutput,
        });
    }

    private static CliParseResult ParseAuth(
        List<string> positionals,
        string? configPath,
        string? dataDirectory,
        bool noColor,
        bool jsonOutput)
    {
        var action = AuthSubcommand.Status;
        if (positionals.Count > 1)
            return CliParseResult.Fail($"Unexpected argument '{positionals[1]}' for 'auth'.");
        if (positionals.Count == 1)
        {
            switch (positionals[0].ToLowerInvariant())
            {
                case "status":
                    action = AuthSubcommand.Status;
                    break;
                case "login":
                    action = AuthSubcommand.Login;
                    break;
                case "logout":
                    action = AuthSubcommand.Logout;
                    break;
                default:
                    return CliParseResult.Fail($"Unknown auth action '{positionals[0]}'. Expected: status, login, logout.");
            }
        }

        return CliParseResult.Ok(new CliOptions
        {
            Command = CliCommandKind.Auth,
            AuthAction = action,
            ConfigPath = configPath,
            DataDirectory = dataDirectory,
            NoColor = noColor,
            JsonOutput = jsonOutput,
        });
    }

    public static bool TryParsePermissionMode(string value, out PermissionMode mode)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "yolo":
                mode = PermissionMode.Yolo;
                return true;
            case "edit":
                mode = PermissionMode.Edit;
                return true;
            case "build":
                mode = PermissionMode.Build;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    public static bool TryParseOutputFormat(string value, out CliOutputFormat format)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "text":
                format = CliOutputFormat.Text;
                return true;
            case "json":
                format = CliOutputFormat.Json;
                return true;
            case "jsonl":
                format = CliOutputFormat.Jsonl;
                return true;
            default:
                format = default;
                return false;
        }
    }

    private static bool TryConsumeValue(
        IReadOnlyList<string> args,
        ref int index,
        string flag,
        string? inlineValue,
        out string value,
        out string error)
    {
        if (inlineValue is null && index >= args.Count)
        {
            value = string.Empty;
            error = $"Option '{flag}' requires a value.";
            return false;
        }
        value = inlineValue ?? args[index++];
        if (flag is not ("-p" or "--prompt") && string.IsNullOrWhiteSpace(value))
        {
            error = $"Option '{flag}' requires a non-empty value.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    public static string GetHelpText(string? topic = null) => topic switch
    {
        "sessions" => """
            Usage: alcoler sessions [action] [options]

            Actions:
              list                       List sessions (default)
              archive <id>               Archive a session by ID or unique prefix
              unarchive <id>             Restore an archived session
              purge-archived             Delete archived sessions in the selected workspace
              rename <id> <title>        Rename a session

            Options:
              -C, --cwd <path>           Filter by workspace directory (default: current directory)
              --all                      List or purge sessions across all workspaces
              --archived                 List archived sessions instead of active sessions
              --limit <n>                Maximum sessions to return (default: 20)
              --json                     Output JSON
              --config <path>            Config file path
              --data-dir <path>          Data directory path
            """,
        "models" => """
            Usage: alcoler models [options]

            Lists enabled providers and models configured in ~/.alcoler/config.json.

            Options:
              --json                     Output JSON
              --config <path>            Config file path
              --data-dir <path>          Data directory path
            """,
        "auth" => """
            Usage: alcoler auth [status|login|logout] [options]

            Manages Sign in with ChatGPT credentials stored in ~/.alcoler/auth.json.

            Actions:
              status                     Show current sign-in status (default)
              login                      Start browser OAuth sign-in flow
              logout                     Revoke and remove stored credentials

            Options:
              --json                     Output JSON (status)
              --data-dir <path>          Data directory path
            """,
        _ => """
            Usage:
              alcoler [options] [prompt]
              alcoler <command> [options]

            Commands:
              sessions                   List, archive, rename, or delete sessions
              models                     List configured providers and models
              auth                       Manage ChatGPT account sign-in
              help [command]             Show help for a command

            Options:
              -p, --prompt <text>        Run a single prompt non-interactively and exit
              -C, --cwd <path>           Workspace directory (default: current directory)
              -r, --resume <id>          Resume a session by ID or unique prefix
              -c, --continue             Continue the most recent session in the workspace
              -m, --model <spec>         Override model (provider:model, model, or provider:model@reasoning)
              --reasoning <level>        Override reasoning effort level
              --mode <yolo|edit|build>   Permission mode
              --plan                     Enable plan mode
              --workflow <name>          Activate a workflow (repeatable, e.g. orchestrator)
              --output-format <fmt>      Headless output format: text (default), json, jsonl
              --config <path>            Alternate config.json path
              --data-dir <path>          Alternate data directory (default: ~/.alcoler)
              --no-browser               Disable headless Chromium browser tool
              --no-mcp                   Disable MCP servers
              --no-color                 Disable ANSI color output
              --show-reasoning           Display reasoning blocks when present
              --verbose                  Show detailed tool inputs and outputs
              -v, --version              Show version
              -h, --help                 Show this help message
            """,
    };
}
