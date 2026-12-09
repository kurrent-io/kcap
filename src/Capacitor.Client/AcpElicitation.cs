using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// An ACP question: options are identified by OptionId (labels may repeat), and a multi-select
/// answer must pick between MinSelections and MaxSelections of them. No options means free text.
public sealed record AcpElicitation(string Prompt, IReadOnlyList<AcpInteractionOption> Options, bool IsMultiSelect, int? MinSelections, int? MaxSelections) {
    /// The fewest options an answer picks; a single-select question takes exactly one.
    public int MinPicks => Math.Max(1, MinSelections ?? 1);

    public int MaxPicks => IsMultiSelect ? Math.Max(MinPicks, MaxSelections ?? Math.Max(1, Options.Count)) : 1;

    /// Whether the answer can be sent: offered options, each once, within the bounds; or text, when there are no options.
    public bool Accepts(AcpAnswer answer) {
        if (Options.Count == 0) return !string.IsNullOrWhiteSpace(answer.FreeText);

        var picked = answer.SelectedOptionIds;
        return picked.Count >= MinPicks && picked.Count <= MaxPicks
            && picked.Distinct(StringComparer.Ordinal).Count() == picked.Count
            && picked.All(id => Options.Any(o => o.OptionId == id));
    }
}
