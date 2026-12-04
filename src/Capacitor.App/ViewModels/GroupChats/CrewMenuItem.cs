using System.Windows.Input;

namespace Capacitor.App.ViewModels.GroupChats;

/// One entry of a crew chip's or the crew bar's menu. A caption is a line of text, not an action. Key names the turn line an
/// entry acts on, so a menu that reads the same for the same lines is kept rather than rebuilt.
public sealed record CrewMenuItem(string Label, ICommand? Command, bool IsDanger = false, bool IsCaption = false, string? Key = null) {
    public static CrewMenuItem Caption(string text, string? key = null) => new(text, null, IsCaption: true, Key: key);

    public bool IsAction => !IsCaption;

    /// Two menus that read the same: an open menu keeps its entries, and with them keyboard focus.
    public static bool SameMenu(IReadOnlyList<CrewMenuItem> a, IReadOnlyList<CrewMenuItem> b) =>
        a.Count == b.Count && a.Zip(b).All(p => (p.First.Label, p.First.Key, p.First.IsDanger, p.First.IsCaption)
            == (p.Second.Label, p.Second.Key, p.Second.IsDanger, p.Second.IsCaption));
}
