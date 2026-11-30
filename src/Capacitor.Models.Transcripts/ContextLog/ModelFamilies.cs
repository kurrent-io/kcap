namespace Capacitor.Models.Transcripts.ContextLog;

/// The family reasoning may cross within: "{vendor}/{model}" with a trailing "[…]" suffix and a trailing -YYYYMMDD cut;
/// "{vendor}/unknown" for a null or blank model. Server and daemon both derive it here; a mismatch drops the reasoning.
public static class ModelFamilies {
    public static string Of(string vendor, string? model) {
        if (string.IsNullOrWhiteSpace(model)) return vendor + "/unknown";

        var family = model.Trim();
        var bracket = family.IndexOf('[');
        if (bracket > 0 && family[^1] == ']') family = family[..bracket];

        if (family.Length > 9 && family[^9] == '-' && family.AsSpan(family.Length - 8).IndexOfAnyExceptInRange('0', '9') < 0)
            family = family[..^9];

        return vendor + "/" + family;
    }
}
