using Alcoler.Cli;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliSlashCommandsTests
{
    [Theory]
    [InlineData("/help", SlashCommandKind.Help, "")]
    [InlineData("/status", SlashCommandKind.Status, "")]
    [InlineData("/model anthropic:claude-sonnet-4-5", SlashCommandKind.Model, "anthropic:claude-sonnet-4-5")]
    [InlineData("/mode build", SlashCommandKind.Mode, "build")]
    [InlineData("/plan write a migration plan", SlashCommandKind.Plan, "write a migration plan")]
    [InlineData("/orchestrator on", SlashCommandKind.Orchestrator, "on")]
    [InlineData("/compact keep errors", SlashCommandKind.Compact, "keep errors")]
    [InlineData("/sessions 5", SlashCommandKind.Sessions, "5")]
    [InlineData("/resume abc123", SlashCommandKind.Resume, "abc123")]
    [InlineData("/new", SlashCommandKind.New, "")]
    [InlineData("/skills", SlashCommandKind.Skills, "")]
    [InlineData("/rename My Session", SlashCommandKind.Rename, "My Session")]
    [InlineData("/clear", SlashCommandKind.Clear, "")]
    [InlineData("/exit", SlashCommandKind.Exit, "")]
    [InlineData("/quit", SlashCommandKind.Exit, "")]
    public void TryParse_RecognizesBuiltInCommands(string input, SlashCommandKind expectedKind, string expectedArg)
    {
        Assert.True(CliSlashCommands.TryParse(input, out var command));
        Assert.Equal(expectedKind, command.Kind);
        Assert.Equal(expectedArg, command.Argument);
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("/custom-skill do something")]
    [InlineData("/")]
    [InlineData("")]
    public void TryParse_IgnoresNonBuiltInInputs(string input)
    {
        Assert.False(CliSlashCommands.TryParse(input, out _));
    }
}
