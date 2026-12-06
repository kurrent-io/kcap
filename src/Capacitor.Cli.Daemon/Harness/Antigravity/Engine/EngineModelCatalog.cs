using System.Text;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>
/// Maps the engine's model catalog, which names models by label and an opaque id, onto the slugs <c>agy models</c>
/// prints, so one <c>--model</c> pick means the same model on either route.
/// </summary>
internal static class EngineModelCatalog {
    static readonly string[] Efforts = ["low", "medium", "high", "xhigh"];

    /// <summary>agy's slug for an engine label: lower-cased, parentheses dropped, words hyphen-joined.
    /// agy names its orchestrator model differently from the label, so that one is special-cased.</summary>
    internal static string SlugFor(string label) {
        if (string.Equals(label.Trim(), "Orchestrator", StringComparison.OrdinalIgnoreCase)) return "gemini-pro-orchestrator";

        var slug = new StringBuilder(label.Length);

        foreach (var word in label.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            var bare = word.Trim('(', ')');
            if (bare.Length == 0) continue;
            if (slug.Length > 0) slug.Append('-');
            slug.Append(bare.ToLowerInvariant());
        }

        return slug.ToString();
    }

    /// <summary>
    /// The engine id for <paramref name="slug"/>, or null when the catalog has no such model. A requested
    /// <paramref name="effort"/> wins over the slug's own effort suffix when the family has that variant, matching
    /// agy's <c>--effort</c> alongside <c>--model</c>; a family without that variant keeps the exact slug.
    /// </summary>
    internal static string? ModelIdFor(IReadOnlyList<(string Label, string ModelId)> catalog, string? slug, string? effort) {
        if (string.IsNullOrWhiteSpace(slug)) return null;

        var bySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (label, id) in catalog) bySlug.TryAdd(SlugFor(label), id);

        if (!string.IsNullOrWhiteSpace(effort)
         && bySlug.TryGetValue($"{FamilyOf(slug)}-{effort.Trim().ToLowerInvariant()}", out var variant))
            return variant;

        return bySlug.GetValueOrDefault(slug);
    }

    static string FamilyOf(string slug) {
        foreach (var effort in Efforts) {
            if (slug.EndsWith($"-{effort}", StringComparison.OrdinalIgnoreCase)) return slug[..^(effort.Length + 1)];
        }

        return slug;
    }
}
