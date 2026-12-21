namespace Alcoler.Cli;

public enum SlashCommandKind
{
    Help,
    Status,
    Model,
    Mode,
    Plan,
    Orchestrator,
    Compact,
    Sessions,
    Resume,
    New,
    Skills,
    Rename,
    Clear,
    Exit,
}

public readonly record struct ParsedSlashCommand(SlashCommandKind Kind, string Argument);

public static class CliSlashCommands
{
    public static bool TryParse(string? line, out ParsedSlashCommand command)
    {
        command = default;
        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '/')
            return false;

        var separator = -1;
        for (var i = 1; i < trimmed.Length; i++)
        {
            if (char.IsWhiteSpace(trimmed[i]))
            {
                separator = i;
                break;
            }
        }

        var name = (separator < 0 ? trimmed[1..] : trimmed[1..separator]).ToLowerInvariant();
        var argument = separator < 0 ? string.Empty : trimmed[(separator + 1)..].Trim();

        SlashCommandKind? kind = name switch
        {
            "help" or "?" => SlashCommandKind.Help,
            "status" => SlashCommandKind.Status,
            "model" => SlashCommandKind.Model,
            "mode" => SlashCommandKind.Mode,
            "plan" => SlashCommandKind.Plan,
            "orchestrator" => SlashCommandKind.Orchestrator,
            "compact" => SlashCommandKind.Compact,
            "sessions" => SlashCommandKind.Sessions,
            "resume" => SlashCommandKind.Resume,
            "new" => SlashCommandKind.New,
            "skills" => SlashCommandKind.Skills,
            "rename" => SlashCommandKind.Rename,
            "clear" => SlashCommandKind.Clear,
            "exit" or "quit" or "q" => SlashCommandKind.Exit,
            _ => null,
        };

        if (kind is null)
            return false;

        command = new ParsedSlashCommand(kind.Value, argument);
        return true;
    }

    public static string HelpText => """
        Slash commands:
          /help                      Show this command list
          /status                    Show current session, model, mode, and context usage
          /model [spec]              List models or switch to provider:model[@reasoning]
          /mode <yolo|edit|build>    Change permission mode
          /plan [on|off|<prompt>]    Toggle plan mode or run a prompt in plan mode
          /orchestrator [on|off|<p>] Toggle orchestrator workflow or send a prompt with it
          /compact [instructions]    Compact conversation history
          /sessions [limit]          List recent sessions in this workspace
          /resume <id-or-prefix>     Switch to an existing session
          /new                       Start a new session in this workspace
          /skills                    List available workspace skills
          /rename <title>            Rename the current session
          /clear                     Clear the terminal screen
          /exit, /quit               Exit Alcoler CLI

        Input tips:
          End a line with '\' to continue onto the next line.
          Press Ctrl+C during a response to interrupt the current turn.
        """;
}
