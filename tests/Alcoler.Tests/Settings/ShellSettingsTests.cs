using System.Text.Json;
using Alcoler.Contracts.Tools;
using Alcoler.ViewModel;
using Alcoler.Views;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace Alcoler.Tests.Settings;

public sealed class ShellSettingsTests
{
    private static readonly ShellEnvironment Cmd = new(@"C:\Windows\System32\cmd.exe", ShellDialect.Cmd);
    private static readonly ShellEnvironment GitBash = new(@"C:\Program Files\Git\bin\bash.exe", ShellDialect.GitBash);

    [Theory]
    [InlineData(null)]
    [InlineData(ShellDialect.Cmd)]
    [InlineData(ShellDialect.GitBash)]
    public async Task SelectedShell_RoundTripsWithoutChangingOtherSettings(ShellDialect? dialect)
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-shell-settings-{Guid.NewGuid():N}.json");
        try
        {
            var config = new WorkbenchConfig([], Theme: "light", BraveApiKey: "preserved");
            using var settings = new SettingsViewModel(config, [Cmd, GitBash], isWindows: true);
            settings.SelectedShell = settings.ShellChoices.Single(choice => choice.Environment?.Dialect == dialect);

            var saved = await settings.SaveAsync(path);
            var loaded = WorkbenchConfig.LoadOrDefault(path);

            Assert.NotNull(saved);
            Assert.Equal(settings.SelectedShell.Environment, loaded.IntegratedTerminalShell);
            Assert.Equal("light", loaded.Theme);
            Assert.Equal("preserved", loaded.BraveApiKey);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            if (dialect is not null)
            {
                var shell = json.RootElement.GetProperty("integratedTerminalShell");
                Assert.Equal(JsonValueKind.String, shell.GetProperty("dialect").ValueKind);
                Assert.False(shell.TryGetProperty("name", out _));
                Assert.False(shell.TryGetProperty("arguments", out _));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void BrowserSection_RoundTripsThroughLoadOrDefault(bool? allowInsecureMockKeychain)
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-browser-settings-{Guid.NewGuid():N}.json");
        try
        {
            var config = new WorkbenchConfig([], Browser: new WorkbenchBrowserConfig(
                EmbeddedView: false, ExecutablePath: "/opt/chrome", Headless: true,
                AllowInsecureMockKeychain: allowInsecureMockKeychain, IdleCloseMinutes: 30));
            config.Save(path);
            var loaded = WorkbenchConfig.LoadOrDefault(path);
            Assert.Equal(config.Browser, loaded.Browser);
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var browser = json.RootElement.GetProperty("browser");
            Assert.False(browser.GetProperty("embeddedView").GetBoolean());
            Assert.Equal("/opt/chrome", browser.GetProperty("executablePath").GetString());
            Assert.True(browser.GetProperty("headless").GetBoolean());
            Assert.Equal(30, browser.GetProperty("idleCloseMinutes").GetInt32());
            if (allowInsecureMockKeychain is { } allowed)
                Assert.Equal(allowed, browser.GetProperty("allowInsecureMockKeychain").GetBoolean());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LegacyConfig_DefaultsToAuto_AndInstalledShellsAreListed()
    {
        using var settings = new SettingsViewModel(new WorkbenchConfig([]), [Cmd, GitBash], isWindows: true);

        Assert.True(settings.SupportsShellSelection);
        Assert.Null(settings.SelectedShell!.Environment);
        Assert.Equal(["Auto (Git Bash, then CMD)", "CMD", "Git Bash"], settings.ShellChoices.Select(choice => choice.Label));
    }

    [Fact]
    public async Task MissingSavedShell_IsPreservedUntilUserSelectsAuto()
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-shell-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsViewModel(new WorkbenchConfig([], IntegratedTerminalShell: GitBash),
                [Cmd], isWindows: true);

            Assert.Equal(GitBash, settings.SelectedShell!.Environment);
            Assert.Contains("unavailable", settings.SelectedShell.Label);
            Assert.Equal(GitBash, (await settings.SaveAsync(path))!.IntegratedTerminalShell);
            settings.SelectedShell = settings.ShellChoices[0];
            Assert.Null((await settings.SaveAsync(path))!.IntegratedTerminalShell);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NonWindows_HidesPickerAndPreservesWindowsPreference()
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-shell-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsViewModel(new WorkbenchConfig([], IntegratedTerminalShell: Cmd),
                [], isWindows: false);
            Assert.False(settings.SupportsShellSelection);
            settings.SelectedShell = settings.ShellChoices[0];
            Assert.Equal(Cmd, (await settings.SaveAsync(path))!.IntegratedTerminalShell);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task EmbeddedBrowserToggle_DefaultsOnAndWritesOnlyWhenTurnedOff()
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-shell-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsViewModel(new WorkbenchConfig([]), [], isWindows: true);
            Assert.True(settings.SupportsEmbeddedBrowserView);
            Assert.True(settings.EmbeddedBrowserView);
            Assert.Null((await settings.SaveAsync(path))!.Browser);
            settings.EmbeddedBrowserView = false;
            Assert.False((await settings.SaveAsync(path))!.Browser!.EmbeddedView);
            settings.EmbeddedBrowserView = true;
            Assert.Null((await settings.SaveAsync(path))!.Browser);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(0, 0)]
    [InlineData(-5, 0)]
    [InlineData(1441, 1440)]
    public void BrowserIdleClose_EffectiveValueIsClamped(int? configured, int expected) =>
        Assert.Equal(expected, new WorkbenchBrowserConfig(IdleCloseMinutes: configured).EffectiveIdleCloseMinutes);

    [Fact]
    public async Task BrowserIdleClose_DefaultsToFifteenAndPersistsTheChoice()
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-browser-idle-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsViewModel(new WorkbenchConfig([]), [], isWindows: false);
            Assert.Equal(15, settings.SelectedBrowserIdleClose!.Minutes);
            Assert.Contains(settings.BrowserIdleCloseChoices, choice => choice.Minutes == 0);

            settings.SelectedBrowserIdleClose = settings.BrowserIdleCloseChoices.Single(choice => choice.Minutes == 0);
            var saved = (await settings.SaveAsync(path))!.Browser;
            Assert.NotNull(saved);
            Assert.Equal(0, saved.IdleCloseMinutes);

            var loaded = WorkbenchConfig.LoadOrDefault(path);
            Assert.Equal(new WorkbenchBrowserConfig(IdleCloseMinutes: 0), loaded.Browser);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NonWindows_HasNoBrowserToggleAndPreservesConfiguredSection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"alcoler-shell-settings-{Guid.NewGuid():N}.json");
        try
        {
            using var settings = new SettingsViewModel(
                new WorkbenchConfig([], Browser: new WorkbenchBrowserConfig(EmbeddedView: false, ExecutablePath: "/opt/chrome")),
                [], isWindows: false);
            Assert.False(settings.SupportsEmbeddedBrowserView);
            settings.EmbeddedBrowserView = true;
            var saved = (await settings.SaveAsync(path))!.Browser;
            Assert.NotNull(saved);
            Assert.False(saved.EmbeddedView);
            Assert.Equal("/opt/chrome", saved.ExecutablePath);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AppliedSettingsBanner_IgnoresSkillAndThemeChanges()
    {
        var config = new WorkbenchConfig([]);

        Assert.Null(SidebarView.AppliedSettingsBanner(config, config with { DisabledSkillPaths = ["C:/skills/demo/SKILL.md"] }));
        Assert.Null(SidebarView.AppliedSettingsBanner(config, config with { Theme = "light" }));
        Assert.Contains("Web search", SidebarView.AppliedSettingsBanner(config, config with { BraveApiKey = "key" }));
        Assert.Contains("MCP", SidebarView.AppliedSettingsBanner(config, config with
        {
            McpServers = [new WorkbenchMcpServerConfig("server", "command")],
        }));
        Assert.Contains("Shell", SidebarView.AppliedSettingsBanner(config, config with { IntegratedTerminalShell = Cmd }));
        Assert.Contains("Restart", SidebarView.AppliedSettingsBanner(config,
            config with { Browser = new WorkbenchBrowserConfig(EmbeddedView: false) }));
    }

    [Fact]
    public void AppliedSettingsBanner_LanguageChangeRequiresRestart()
    {
        var config = new WorkbenchConfig([], Language: "en");

        Assert.Null(SidebarView.AppliedSettingsBanner(config, config with { Language = "en" }));
        var banner = SidebarView.AppliedSettingsBanner(config, config with { Language = "zh" });
        Assert.NotNull(banner);
        Assert.Contains("Restart", banner);
    }

    [AvaloniaFact]
    public void SettingsDialog_RuntimeShellPickerUpdatesSelectionAndPreservesDraft()
    {
        var dialog = new SettingsDialog(new WorkbenchConfig([]));
        try
        {
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            var settings = Assert.IsType<SettingsViewModel>(dialog.DataContext);
            var tab = dialog.FindControl<RadioButton>("RuntimeTab")!;
            Assert.Equal(OperatingSystem.IsWindows(), tab.IsVisible);
            if (!settings.SupportsShellSelection)
                return;

            tab.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            var panel = dialog.FindControl<ScrollViewer>("RuntimePanel")!;
            var picker = dialog.FindControl<ComboBox>("ShellPicker")!;
            Assert.True(panel.IsVisible);
            Assert.Equal("Runtime", dialog.FindControl<TextBlock>("SectionTitle")!.Text);
            Assert.True(picker.Bounds.Width > 0);
            var selected = settings.ShellChoices.First(choice => choice.Environment?.Dialect == ShellDialect.Cmd);
            picker.SelectedItem = selected;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(selected, settings.SelectedShell);

            dialog.FindControl<RadioButton>("AppearanceTab")!.IsChecked = true;
            Assert.False(panel.IsVisible);
            tab.IsChecked = true;
            Assert.Same(selected, picker.SelectedItem);
        }
        finally
        {
            dialog.Close();
        }
    }
}
