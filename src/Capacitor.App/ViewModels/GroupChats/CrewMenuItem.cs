using System.Windows.Input;

namespace Capacitor.App.ViewModels.GroupChats;

/// One entry of a crew chip's or the crew bar's menu. A caption is a line of text, not an action.
public sealed record CrewMenuItem(string Label, ICommand? Command, bool IsDanger = false, bool IsCaption = false) {
    public static CrewMenuItem Caption(string text) => new(text, null, IsCaption: true);

    public bool IsAction => !IsCaption;
}
