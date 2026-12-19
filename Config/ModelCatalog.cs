using System.Text.Json;

namespace Kite.Config;

internal sealed class ModelCatalog {
    private const string ResourceName = "kite.presets.json";

    private ModelCatalog(IReadOnlyList<ProviderPreset> providers) => Providers = providers;

    public IReadOnlyList<ProviderPreset> Providers { get; }

    public IEnumerable<(ProviderPreset Provider, ModelPreset Model)> Models => Providers
        .SelectMany(provider => provider.Models.Select(model => (provider, model)));

    public static ModelCatalog Load() {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException(
                               $"Missing embedded resource {ResourceName}. The build is incomplete; rebuild the app.");
        using var reader = new StreamReader(stream);

        PresetCatalog catalog;
        try {
            catalog = JsonSerializer.Deserialize(reader.ReadToEnd(), ConfigJsonContext.Default.PresetCatalog)
                      ?? throw new InvalidOperationException($"Could not parse {ResourceName}: empty content");
        } catch (JsonException ex) {
            throw new InvalidOperationException($"Could not parse {ResourceName}: {ex.Message}", ex);
        }

        foreach (var provider in catalog.Providers) {
            foreach (var model in provider.Models) {
                model.Bind(provider);
            }
        }

        return new ModelCatalog(catalog.Providers);
    }

    private ProviderPreset? FindProvider(string providerId) => Providers
        .FirstOrDefault(provider => provider.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));

    public ModelPreset? FindModel(string providerId, string modelId) => FindProvider(providerId)?.Models
        .FirstOrDefault(model => model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));

    public (ProviderPreset Provider, ModelPreset Model) ResolveSelection(ModelSelection selection) {
        var provider = FindProvider(selection.Provider)
                       ?? throw new InvalidOperationException($"Unknown provider '{selection.Provider}' in state.json");
        var model = provider.Models.FirstOrDefault(m => m.Id.Equals(selection.Model, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(
                        $"Unknown model '{selection.Model}' for provider '{provider.Id}' in state.json");
        return (provider, model);
    }

    internal sealed class PresetCatalog {
        public required List<ProviderPreset> Providers { get; init; }
    }
}