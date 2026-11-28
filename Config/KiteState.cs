namespace Kite.Config;

internal sealed record ModelSelection(string Provider, string Model, string? Variant = null);

internal sealed class KiteState {
    public ModelSelection? Current { get; set; }

    public static KiteState Load() {
        var state = JsonFile.Load(Paths.State, ConfigJsonContext.Default.KiteState, "state");
        state.Validate();
        return state;
    }

    public void Validate() {
        if (Current is null) return;

        if (string.IsNullOrWhiteSpace(Current.Provider) ||
            string.IsNullOrWhiteSpace(Current.Model) ||
            (Current.Variant is not null && string.IsNullOrWhiteSpace(Current.Variant))) {
            throw new InvalidOperationException("State contains an empty provider, model, or variant");
        }
    }

    public void Save() {
        Validate();
        JsonFile.Save(Paths.State, this, ConfigJsonContext.Default.KiteState, "state");
    }
}