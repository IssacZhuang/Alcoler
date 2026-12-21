using Alcoler.Contracts.Models;

namespace Alcoler;

public sealed record ConfiguredModelEntry(
    string ProviderId,
    string ProviderLabel,
    string ProviderKind,
    string ModelId,
    string DisplayName,
    IReadOnlyList<string> ReasoningLevels,
    bool IsDefault);

public static class ModelResolver
{
    public static IReadOnlyList<ConfiguredModelEntry> ListModels(WorkbenchConfig config)
    {
        var defaultSelection = WorkbenchModelCatalog.DefaultSelection(config);
        List<ConfiguredModelEntry> entries = [];
        foreach (var provider in config.Providers.Where(p => p.Enabled))
        {
            foreach (var model in provider.Models.Where(m => m.Enabled))
            {
                var props = WorkbenchModelCatalog.Resolve(provider, model);
                var isDefault = defaultSelection is not null
                    && defaultSelection.ProviderId == provider.EffectiveId
                    && defaultSelection.ModelId == model.ModelId;
                entries.Add(new ConfiguredModelEntry(
                    provider.EffectiveId,
                    provider.Label,
                    provider.Kind,
                    model.ModelId,
                    model.DisplayName ?? model.ModelId,
                    props.ReasoningLevels ?? [],
                    isDefault));
            }
        }
        return entries;
    }

    public static bool TryResolve(
        WorkbenchConfig config,
        string? modelSpec,
        string? reasoningOverride,
        out ModelSelection? selection,
        out string? error,
        ModelSelection? currentSelection = null)
    {
        selection = null;
        error = null;
        var models = ListModels(config);
        if (models.Count == 0)
        {
            error = "No enabled models configured. Configure a provider and enable a model first.";
            return false;
        }

        var reasoning = string.IsNullOrWhiteSpace(reasoningOverride) ? null : reasoningOverride.Trim();
        ModelSelection basis;
        ConfiguredModelEntry model;
        if (string.IsNullOrWhiteSpace(modelSpec))
        {
            var configured = currentSelection is null
                ? models.FirstOrDefault(m => m.IsDefault)
                : models.FirstOrDefault(m => Same(m.ProviderId, currentSelection.ProviderId)
                    && m.ModelId == currentSelection.ModelId);
            if (configured is null)
            {
                error = $"Saved model '{FormatSelection(currentSelection)}' is unavailable. Specify an enabled model.";
                return false;
            }
            model = configured;
            basis = currentSelection ?? DefaultFor(model);
        }
        else
        {
            var spec = modelSpec.Trim();
            var matches = Match(config, models, spec);
            var at = spec.LastIndexOf('@');
            if (matches.Length == 0 && at > 0 && at < spec.Length - 1)
            {
                reasoning ??= spec[(at + 1)..].Trim();
                spec = spec[..at].Trim();
                matches = Match(config, models, spec);
            }

            if (matches.Length == 0)
            {
                error = $"Model '{spec}' was not found in enabled providers.";
                return false;
            }
            if (matches.Length > 1)
            {
                var alternatives = string.Join(", ", matches.Select(m => $"{m.ProviderId}:{m.ModelId}"));
                error = $"Model '{spec}' is ambiguous ({alternatives}). Specify a unique provider ID and model.";
                return false;
            }
            model = matches[0];
            basis = DefaultFor(model);
        }

        if (reasoning is not null)
        {
            var canonical = model.ReasoningLevels.FirstOrDefault(level => Same(level, reasoning));
            if (canonical is null)
            {
                var allowed = model.ReasoningLevels.Count == 0 ? "none" : string.Join(", ", model.ReasoningLevels);
                error = $"Reasoning level '{reasoning}' is not supported by {model.ProviderId}:{model.ModelId}. Allowed: {allowed}.";
                return false;
            }
            basis = basis with { Options = (basis.Options ?? new ModelCallOptions()) with { ReasoningLevel = canonical } };
        }

        selection = basis;
        return true;
    }

    private static ModelSelection DefaultFor(ConfiguredModelEntry model) =>
        new(model.ProviderId, model.ModelId, new ModelCallOptions(ReasoningLevel: model.ReasoningLevels.LastOrDefault()));

    private static ConfiguredModelEntry[] Match(
        WorkbenchConfig config, IReadOnlyList<ConfiguredModelEntry> models, string spec)
    {
        var colon = spec.IndexOf(':');
        if (colon > 0)
        {
            var provider = spec[..colon].Trim();
            var model = spec[(colon + 1)..].Trim();
            // A disabled provider ID must not silently fall through to a different provider's display name.
            if (config.Providers.Any(p => Same(p.EffectiveId, provider)))
                return [.. models.Where(m => Same(m.ProviderId, provider) && Same(m.ModelId, model))];
            if (models.Any(m => Same(m.ProviderLabel, provider)))
                return [.. models.Where(m => Same(m.ProviderLabel, provider) && Same(m.ModelId, model))];
        }

        return [.. models.Where(m => Same(m.ModelId, spec))];
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static string FormatSelection(ModelSelection? selection)
    {
        if (selection is null)
            return "(none)";
        var reasoning = selection.Options?.ReasoningLevel;
        return string.IsNullOrWhiteSpace(reasoning)
            ? $"{selection.ProviderId}:{selection.ModelId}"
            : $"{selection.ProviderId}:{selection.ModelId}@{reasoning}";
    }
}
