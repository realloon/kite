using System.Text.Json;

namespace Kite.Config;

internal sealed class ModelCatalog {
    private const string ResourceName = "kite.presets.json";

    private ModelCatalog(IReadOnlyList<ProviderPreset> providers) => Providers = providers;

    public IReadOnlyList<ProviderPreset> Providers { get; }

    public IEnumerable<(ProviderPreset Provider, ModelPreset Model)> Models => Providers
        .SelectMany(provider => provider.Models.Select(model => (provider, model)));

    public static ModelCatalog Load() {
        var builtin = LoadEmbedded();
        var user = JsonFile.Load(Paths.Providers, ConfigJsonContext.Default.PresetCatalog, "providers");
        var providers = Merge(builtin.Providers, user.Providers);

        foreach (var provider in providers) {
            foreach (var model in provider.Models) {
                model.Bind(provider);
            }
        }

        return new ModelCatalog(providers);
    }

    private static PresetCatalog LoadEmbedded() {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new InvalidOperationException(
                               $"Missing embedded resource {ResourceName}. The build is incomplete; rebuild the app.");
        using var reader = new StreamReader(stream);

        try {
            return JsonSerializer.Deserialize(reader.ReadToEnd(), ConfigJsonContext.Default.PresetCatalog)
                   ?? throw new InvalidOperationException($"Could not parse {ResourceName}: empty content");
        } catch (JsonException ex) {
            throw new InvalidOperationException($"Could not parse {ResourceName}: {ex.Message}", ex);
        }
    }

    private static List<ProviderPreset> Merge(List<ProviderPreset> builtin, List<ProviderPreset> user) {
        var providers = new List<ProviderPreset>(builtin.Count + user.Count);
        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in builtin) {
            AddProvider(provider, "embedded presets.json", providers, providerIds);
        }

        foreach (var provider in user) {
            AddProvider(provider, Paths.Providers, providers, providerIds);
        }

        return providers.Count > 0
            ? providers
            : throw new InvalidOperationException(
                $"No providers configured in embedded presets.json or {Paths.Providers}");
    }

    private static void AddProvider(ProviderPreset provider, string source, List<ProviderPreset> providers,
        HashSet<string> providerIds) {
        if (string.IsNullOrWhiteSpace(provider.Id)) {
            throw new InvalidOperationException($"A provider in {source} is missing an id");
        }

        if (string.IsNullOrWhiteSpace(provider.BaseUrl)) {
            throw new InvalidOperationException($"Provider '{provider.Id}' in {source} is missing a baseUrl");
        }

        if (provider.Models.Count == 0) {
            throw new InvalidOperationException($"Provider '{provider.Id}' in {source} has no models");
        }

        if (!providerIds.Add(provider.Id)) {
            throw new InvalidOperationException(
                $"Provider '{provider.Id}' in {source} duplicates an existing provider id; provider ids must be unique " +
                $"across embedded presets.json and {Paths.Providers}");
        }

        var modelIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in provider.Models) {
            if (string.IsNullOrWhiteSpace(model.Id)) {
                throw new InvalidOperationException($"A model in provider '{provider.Id}' ({source}) is missing an id");
            }

            if (!modelIds.Add(model.Id)) {
                throw new InvalidOperationException(
                    $"Model '{model.Id}' in provider '{provider.Id}' ({source}) is duplicated");
            }
        }

        providers.Add(provider);
    }

    private ProviderPreset? FindProvider(string providerId) => Providers
        .FirstOrDefault(provider => provider.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));

    public ModelPreset? FindModel(string providerId, string modelId) => FindProvider(providerId)?.Models
        .FirstOrDefault(model => model.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));

    public (ProviderPreset Provider, ModelPreset Model) ResolveSelection(ModelSelection selection) {
        var provider = FindProvider(selection.Provider)
                       ?? throw new InvalidOperationException($"Unknown provider '{selection.Provider}' in state.json");
        var model =
            provider.Models.FirstOrDefault(m => m.Id.Equals(selection.Model, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Unknown model '{selection.Model}' for provider '{provider.Id}' in state.json");
        return (provider, model);
    }

    internal sealed class PresetCatalog {
        public List<ProviderPreset> Providers { get; init; } = [];
    }
}