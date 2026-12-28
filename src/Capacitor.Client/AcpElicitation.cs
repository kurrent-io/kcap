using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// An ACP question: options are identified by OptionId (labels may repeat), and a multi-select
/// answer must pick between MinSelections and MaxSelections of them. No options means free text.
public sealed record AcpElicitation(string Prompt, IReadOnlyList<AcpInteractionOption> Options, bool IsMultiSelect, int? MinSelections, int? MaxSelections) {
    /// The fewest options an answer picks; a single-select question takes exactly one, whatever bounds it carries.
    public int MinPicks => IsMultiSelect ? Math.Max(1, MinSelections ?? 1) : 1;

    public int MaxPicks => IsMultiSelect ? Math.Max(MinPicks, MaxSelections ?? Math.Max(1, Options.Count)) : 1;

    /// Whether the answer can be sent: offered options, each once, within the bounds; or text and no options, when there are none.
    public bool Accepts(AcpAnswer answer) {
        var picked = answer.SelectedOptionIds;
        if (Options.Count == 0) return picked.Count == 0 && !string.IsNullOrWhiteSpace(answer.FreeText);

        return picked.Count >= MinPicks && picked.Count <= MaxPicks
            && picked.Distinct(StringComparer.Ordinal).Count() == picked.Count
            && picked.All(id => Options.Any(o => o.OptionId == id));
    }
}
