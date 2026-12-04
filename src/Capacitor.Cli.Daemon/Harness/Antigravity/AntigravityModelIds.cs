using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>agy lists a model once per effort level, as <c>{base}-{level}</c> labelled
/// <c>{name} (Level)</c>. <c>--model</c> also takes the bare base with <c>--effort</c>, and refuses a
/// suffixed id whose level differs from <c>--effort</c>.</summary>
internal static class AntigravityModelIds {
    static readonly (string Level, string Label)[] Levels =
        [("low", "Low"), ("medium", "Medium"), ("high", "High"), ("xhigh", "XHigh"), ("max", "Max")];

    public static string WithoutEffort(string id) {
        foreach (var (level, _) in Levels)
            if (id.EndsWith($"-{level}", StringComparison.Ordinal)) return id[..^(level.Length + 1)];

        return id;
    }

    /// <summary>One option per base model. A row counts as a variant only when its id and its label name
    /// the same level.</summary>
    public static List<VendorModelOption> Group(IReadOnlyList<(string Id, string Label)> rows) {
        var variants = rows.Select(Variant).ToList();
        var anyVariant = variants.Any(v => v is not null);
        var models = new List<VendorModelOption>();

        for (var i = 0; i < rows.Count; i++) {
            var (id, label) = rows[i];
            var option = variants[i] is { } variant
                ? new VendorModelOption(variant.Base, variant.Name,
                    [.. Levels.Select(l => l.Level).Where(level => variants.Any(v => v is { } other && other.Base == variant.Base && other.Level == level))])
                // A row labelled by its id alone says nothing about effort.
                : new VendorModelOption(id, label, anyVariant && label != id ? [] : null);

            if (models.All(m => m.Value != option.Value)) models.Add(option);
        }

        return models;
    }

    static (string Base, string Name, string Level)? Variant((string Id, string Label) row) {
        foreach (var (level, levelLabel) in Levels) {
            var suffix = $" ({levelLabel})";
            if (row.Id.EndsWith($"-{level}", StringComparison.Ordinal) && row.Label.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return (row.Id[..^(level.Length + 1)], row.Label[..^suffix.Length], level);
        }

        return null;
    }
}
