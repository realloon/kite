using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kite.Config;

[JsonConverter(typeof(JsonStringEnumConverter<ModelApi>))]
internal enum ModelApi {
    Responses,
    Completions
}

internal sealed class ProviderPreset {
    public required string Id { get; init; }
    public required string BaseUrl { get; init; }
    public required List<ModelPreset> Models { get; init; }
}

internal sealed class ModelLimit {
    public int Context { get; init; } = 32_768;
    public int Output { get; init; } = 4_096;
}

internal sealed record ModelPrice(double Input, double Output, double CacheRead, double CacheWrite = 0);

[JsonConverter(typeof(ModelCostConverter))]
internal abstract record ModelCost(string Currency) {
    public abstract ModelPrice CurrentPrice();
}

internal sealed record FlatCost(string Currency, ModelPrice Price) : ModelCost(Currency) {
    public override ModelPrice CurrentPrice() => Price;
}

internal sealed record TieredCost(string Currency, ModelPrice Peak, ModelPrice OffPeak) : ModelCost(Currency) {
    public override ModelPrice CurrentPrice() {
        var cst = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
        var isWorkday = cst.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
        var time = cst.TimeOfDay;
        var isPeakTime = (time >= new TimeSpan(9, 0, 0) && time < new TimeSpan(12, 0, 0)) ||
                         (time >= new TimeSpan(14, 0, 0) && time < new TimeSpan(18, 0, 0));
        return isWorkday && isPeakTime ? Peak : OffPeak;
    }
}

internal sealed class ModelCostConverter : JsonConverter<ModelCost> {
    public override ModelCost Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        var currency = root.TryGetProperty("currency", out var prop) && prop.GetString() is { Length: > 0 } value
            ? value
            : "$";

        return root.TryGetProperty("peak", out var peak)
            ? new TieredCost(currency, ReadPrice(peak), ReadPrice(root.GetProperty("off_peak")))
            : new FlatCost(currency, ReadPrice(root));
    }

    public override void Write(Utf8JsonWriter writer, ModelCost value, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    private static ModelPrice ReadPrice(JsonElement element) => new(
        element.GetProperty("input").GetDouble(),
        element.GetProperty("output").GetDouble(),
        element.GetProperty("cache_read").GetDouble(),
        element.TryGetProperty("cache_write", out var cacheWrite) ? cacheWrite.GetDouble() : 0);
}

internal sealed class ModelPreset {
    public required string Id { get; init; }
    public ModelApi Api { get; init; } = ModelApi.Responses;

    [JsonIgnore]
    public string ProviderId { get; private set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;
    public ModelLimit Limit { get; init; } = new();
    public string Instructions { get; set; } = "$default";
    public List<string> Variants { get; init; } = [];
    public List<JsonElement> Tools { get; init; } = [];
    public required ModelCost Cost { get; init; }

    internal void Bind(ProviderPreset provider) {
        ProviderId = provider.Id;
        if (string.IsNullOrWhiteSpace(BaseUrl)) {
            BaseUrl = provider.BaseUrl;
        }

        Instructions = PromptStore.Resolve(Instructions);
    }
}