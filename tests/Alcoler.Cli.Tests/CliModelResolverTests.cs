using Alcoler;
using Alcoler.Contracts.Models;
using Xunit;

namespace Alcoler.Cli.Tests;

public sealed class CliModelResolverTests
{
    private static WorkbenchConfig SampleConfig() => new(
        Providers:
        [
            new WorkbenchProviderConfig(
                Kind: "anthropic",
                BaseUrl: "https://api.anthropic.com",
                ApiKey: "k1",
                Id: "anthropic",
                Name: "Anthropic",
                Models:
                [
                    new WorkbenchModelConfig("claude-sonnet-4-5", ReasoningLevels: ["low", "medium", "high"]),
                    new WorkbenchModelConfig("shared-model", ReasoningLevels: ["low", "high"]),
                    new WorkbenchModelConfig("disabled-model", Enabled: false),
                ]),
            new WorkbenchProviderConfig(
                Kind: "openai-compatible",
                BaseUrl: "https://api.example.com/v1",
                ApiKey: "k2",
                Id: "custom",
                Name: "Custom",
                Models:
                [
                    new WorkbenchModelConfig("shared-model", ReasoningLevels: ["medium"]),
                ]),
        ],
        DefaultModel: new WorkbenchDefaultModelConfig("anthropic", "claude-sonnet-4-5"));

    [Fact]
    public void TryResolve_DefaultAndReasoningOverride_Works()
    {
        var config = SampleConfig();
        Assert.True(ModelResolver.TryResolve(config, null, "low", out var selection, out var error));
        Assert.Null(error);
        Assert.Equal("anthropic", selection!.ProviderId);
        Assert.Equal("claude-sonnet-4-5", selection.ModelId);
        Assert.Equal("low", selection.Options?.ReasoningLevel);
    }

    [Fact]
    public void TryResolve_ProviderModelAndInlineReasoning_Works()
    {
        var config = SampleConfig();
        Assert.True(ModelResolver.TryResolve(config, "anthropic:claude-sonnet-4-5@medium", null, out var selection, out var error));
        Assert.Null(error);
        Assert.Equal("anthropic", selection!.ProviderId);
        Assert.Equal("claude-sonnet-4-5", selection.ModelId);
        Assert.Equal("medium", selection.Options?.ReasoningLevel);
    }

    [Fact]
    public void TryResolve_AmbiguousBareModel_FailsWithHelpfulError()
    {
        var config = SampleConfig();
        Assert.False(ModelResolver.TryResolve(config, "shared-model", null, out _, out var error));
        Assert.Contains("ambiguous", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryResolve_DisabledModelOrInvalidReasoning_Fails()
    {
        var config = SampleConfig();
        Assert.False(ModelResolver.TryResolve(config, "disabled-model", null, out _, out _));
        Assert.False(ModelResolver.TryResolve(config, "anthropic:claude-sonnet-4-5@max", null, out _, out var error));
        Assert.Contains("not supported", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReasoningOverrideUsesSavedModelAndRetainsOtherOptions()
    {
        var saved = new ModelSelection("custom", "shared-model", new ModelCallOptions(MaxOutputTokens: 512));
        var config = SampleConfig();
        Assert.True(ModelResolver.TryResolve(config, null, "MEDIUM", out var resolved, out _, saved));
        Assert.Equal(saved with { Options = new ModelCallOptions("medium", 512) }, resolved);
        Assert.False(ModelResolver.TryResolve(config, null, "high", out _, out var error, saved));
        Assert.Contains("custom:shared-model", error);
        Assert.True(ModelResolver.TryResolve(config, null, null, out resolved, out _, saved));
        Assert.Equal(saved, resolved);
    }

    [Fact]
    public void ProviderIdWinsOverLabelAndDisabledIdDoesNotFallBackToLabel()
    {
        var config = SampleConfig();
        var shadow = config.Providers[0] with { Name = "custom" };
        var target = config.Providers[1];
        var collision = config with { Providers = [shadow, target] };
        Assert.True(ModelResolver.TryResolve(collision, "custom:shared-model", null, out var selected, out _));
        Assert.Equal(target.Id, selected!.ProviderId);
        var disabled = config with { Providers = [shadow, target with { Enabled = false }] };
        Assert.False(ModelResolver.TryResolve(disabled, "custom:shared-model", null, out _, out _));
    }

    [Fact]
    public void SharedProviderLabelRequiresAnExplicitId()
    {
        var config = SampleConfig();
        var duplicate = config with { Providers = [.. config.Providers.Select(p => p with { Name = "Company" })] };
        Assert.False(ModelResolver.TryResolve(duplicate, "Company:shared-model", null, out _, out var error));
        Assert.Contains("ambiguous", error);
        Assert.Contains("anthropic:shared-model", error);
        Assert.Contains("custom:shared-model", error);
    }

    [Fact]
    public void UnavailableSelectionNeverSilentlyChangesProvider()
    {
        Assert.False(ModelResolver.TryResolve(new WorkbenchConfig([]), null, null, out _, out var error));
        Assert.Contains("No enabled models", error);
        var saved = new ModelSelection("deleted", "shared-model");
        Assert.False(ModelResolver.TryResolve(SampleConfig(), null, null, out _, out error, saved));
        Assert.Contains("deleted:shared-model", error);
        Assert.True(ModelResolver.TryResolve(SampleConfig(), "custom:shared-model", null, out var replacement, out _, saved));
        Assert.Equal("custom", replacement!.ProviderId);
    }

    [Fact]
    public void LiteralModelSeparatorsAndNoReasoningLevelsAreSupported()
    {
        var provider = SampleConfig().Providers[1] with
        {
            Models = [new WorkbenchModelConfig("family:tag@2025", ReasoningLevels: [])],
        };
        var config = new WorkbenchConfig([provider]);
        Assert.True(ModelResolver.TryResolve(config, "family:tag@2025", null, out var selected, out _));
        Assert.Equal("custom:family:tag@2025", ModelResolver.FormatSelection(selected));
        Assert.False(ModelResolver.TryResolve(config, "custom:family:tag@2025", "low", out _, out _));
    }
}
