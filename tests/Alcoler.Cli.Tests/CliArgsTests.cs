using Alcoler.Cli;
using Alcoler.Contracts.Permissions;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliArgsTests
{
    [Theory]
    [InlineData("--data-dir")]
    [InlineData("--cwd")]
    [InlineData("--config")]
    public void PurgeRejectsEmptyScopeInsteadOfUsingDefaults(string flag)
    {
        Assert.False(CliArgs.Parse(["sessions", "purge-archived", flag, " "]).IsSuccess);
        Assert.False(CliArgs.Parse(["sessions", "purge-archived", flag + "="]).IsSuccess);
    }

    [Fact]
    public void Parse_EmptyArgs_DefaultsToInteractiveRun()
    {
        var result = CliArgs.Parse([]);
        Assert.True(result.IsSuccess);
        Assert.Equal(CliCommandKind.Run, result.Options!.Command);
        Assert.Null(result.Options.Prompt);
        Assert.Equal(CliOutputFormat.Text, result.Options.OutputFormat);
    }

    [Fact]
    public void Parse_PromptAndOptions_PopulatesAllFields()
    {
        var result = CliArgs.Parse([
            "-p", "Fix tests",
            "-C", "/repo",
            "-m", "anthropic:claude-sonnet-4-5@high",
            "--mode=edit",
            "--plan",
            "--workflow", "orchestrator",
            "--output-format", "jsonl",
            "--no-browser",
            "--no-mcp",
            "--no-color",
            "--show-reasoning",
            "--verbose",
            "--data-dir", "/tmp/alco",
        ]);

        Assert.True(result.IsSuccess);
        var opts = result.Options!;
        Assert.Equal(CliCommandKind.Run, opts.Command);
        Assert.Equal("Fix tests", opts.Prompt);
        Assert.Equal("/repo", opts.WorkspaceRoot);
        Assert.Equal("anthropic:claude-sonnet-4-5@high", opts.ModelSpec);
        Assert.Equal(PermissionMode.Edit, opts.PermissionMode);
        Assert.True(opts.PlanEnabled);
        Assert.Equal(["orchestrator"], opts.Workflows);
        Assert.Equal(CliOutputFormat.Jsonl, opts.OutputFormat);
        Assert.True(opts.DisableBrowser);
        Assert.True(opts.DisableMcp);
        Assert.True(opts.NoColor);
        Assert.True(opts.ShowReasoning);
        Assert.True(opts.Verbose);
        Assert.Equal("/tmp/alco", opts.DataDirectory);
    }

    [Fact]
    public void Parse_PositionalPromptAndEndOfOptions_JoinsWords()
    {
        var result = CliArgs.Parse(["--no-color", "--", "-explain", "this"]);
        Assert.True(result.IsSuccess);
        Assert.Equal("-explain this", result.Options!.Prompt);
    }

    [Fact]
    public void Parse_ContinueAndResumeTogether_Fails()
    {
        var result = CliArgs.Parse(["--continue", "--resume", "abc123"]);
        Assert.False(result.IsSuccess);
        Assert.Contains("--continue", result.Error);
    }

    [Fact]
    public void Parse_BothPromptFlagAndPositional_Fails()
    {
        var result = CliArgs.Parse(["-p", "hello", "extra"]);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public void Parse_InvalidModeOrFormat_Fails()
    {
        Assert.False(CliArgs.Parse(["--mode", "invalid"]).IsSuccess);
        Assert.False(CliArgs.Parse(["--output-format", "xml"]).IsSuccess);
        Assert.False(CliArgs.Parse(["--unknown-flag"]).IsSuccess);
        Assert.False(CliArgs.Parse(["-m"]).IsSuccess);
    }

    [Fact]
    public void Parse_SessionsSubcommands_Work()
    {
        var list = CliArgs.Parse(["sessions", "--all", "--archived", "--limit", "5", "--json"]);
        Assert.True(list.IsSuccess);
        Assert.Equal(CliCommandKind.Sessions, list.Options!.Command);
        Assert.Equal(SessionsSubcommand.List, list.Options.SessionsAction);
        Assert.True(list.Options.AllWorkspaces);
        Assert.True(list.Options.Archived);
        Assert.Equal(5, list.Options.Limit);
        Assert.True(list.Options.JsonOutput);

        var rename = CliArgs.Parse(["sessions", "rename", "abc123", "New", "Session", "Title"]);
        Assert.True(rename.IsSuccess);
        Assert.Equal(SessionsSubcommand.Rename, rename.Options!.SessionsAction);
        Assert.Equal("abc123", rename.Options.TargetSessionId);
        Assert.Equal("New Session Title", rename.Options.RenameTitle);

        var purge = CliArgs.Parse(["sessions", "purge-archived"]);
        Assert.True(purge.IsSuccess);
        Assert.Equal(SessionsSubcommand.PurgeArchived, purge.Options!.SessionsAction);

        Assert.False(CliArgs.Parse(["sessions", "archive"]).IsSuccess);
        Assert.False(CliArgs.Parse(["sessions", "purge-archived", "extra"]).IsSuccess);
        Assert.False(CliArgs.Parse(["sessions", "purge-archived", "--all", "-C", "."]).IsSuccess);
    }

    [Fact]
    public void Parse_ModelsAndAuthAndHelp_Work()
    {
        var models = CliArgs.Parse(["models", "--json"]);
        Assert.True(models.IsSuccess);
        Assert.Equal(CliCommandKind.Models, models.Options!.Command);
        Assert.True(models.Options.JsonOutput);

        var auth = CliArgs.Parse(["auth", "logout"]);
        Assert.True(auth.IsSuccess);
        Assert.Equal(CliCommandKind.Auth, auth.Options!.Command);
        Assert.Equal(AuthSubcommand.Logout, auth.Options.AuthAction);

        var help = CliArgs.Parse(["sessions", "--help"]);
        Assert.True(help.IsSuccess);
        Assert.Equal(CliCommandKind.Help, help.Options!.Command);
        Assert.Equal("sessions", help.Options.HelpTopic);

        var version = CliArgs.Parse(["--version"]);
        Assert.True(version.IsSuccess);
        Assert.Equal(CliCommandKind.Version, version.Options!.Command);
    }
}
