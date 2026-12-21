using System.Text.Json;
using Alcoler.Cli.Rendering;

namespace Alcoler.Cli.Commands;

public static class ModelsCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static int Execute(
        WorkbenchConfig config,
        CliOptions options,
        TextWriter stdout,
        AnsiStyle style)
    {
        var models = ModelResolver.ListModels(config);
        if (options.JsonOutput)
        {
            var payload = models.Select(m => new
            {
                providerId = m.ProviderId,
                providerLabel = m.ProviderLabel,
                providerKind = m.ProviderKind,
                modelId = m.ModelId,
                displayName = m.DisplayName,
                reasoningLevels = m.ReasoningLevels,
                isDefault = m.IsDefault,
            });
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
            return CliExitCodes.Success;
        }

        if (models.Count == 0)
        {
            stdout.WriteLine(style.Dim("No enabled models configured. Configure providers in ~/.alcoler/config.json."));
            return CliExitCodes.Success;
        }

        foreach (var model in models)
        {
            var marker = model.IsDefault ? style.Green("*") : " ";
            var id = $"{model.ProviderId}:{model.ModelId}";
            var reasoning = model.ReasoningLevels.Count > 0
                ? $"  {style.Dim($"reasoning: {string.Join(",", model.ReasoningLevels)}")}"
                : string.Empty;
            stdout.WriteLine($"{marker} {style.Cyan(id)}  {style.Dim($"({model.ProviderLabel})")}{reasoning}");
        }
        return CliExitCodes.Success;
    }
}
