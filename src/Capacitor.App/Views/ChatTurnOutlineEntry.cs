using System.Globalization;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// A turn in the outline. The first entry of each day names that day beside its time.
internal sealed record ChatTurnOutlineEntry(
    ChatTurnDestination Destination,
    bool IsCurrent = false,
    bool StartsDay = false,
    bool ShowNumberColumn = true) {
    public string Title => Destination.Title;
    public string Detail => Destination.Detail;

    /// Synthetic or partial rows (such as a continued turn whose prompt is still unloaded) read quietly beside real prompts.
    public bool IsQuiet => Destination.Partial
        || Destination.Row is not (UserTurnItem { IsUndelivered: false } or ShellCommandItem { HasCommand: true });

    /// A prompt's number, which the row shows beside its words; other destinations, and prompts while earlier
    /// history is not loaded, show none.
    public string Number => Destination is { Row: UserTurnItem { IsUndelivered: false }, Number: > 0, Numbered: true }
        ? Destination.Number.ToString(CultureInfo.CurrentCulture) : "";

    /// A prompt's own words lead its row; any other destination is named by its kind first.
    public string Summary => Destination switch {
        { Row: UserTurnItem { IsUndelivered: false } } => Destination.Detail,
        { Partial: true, Row: AssistantTextItem } when Destination.Detail.Length > 0 && Destination.Detail != "Agent reply" =>
            $"{Destination.Title} · {Destination.Detail}",
        { Partial: true } => Destination.Title,
        { Detail.Length: 0 } => Destination.Title,
        _ => $"{Destination.Title} · {Destination.Detail}",
    };

    public string When => Destination.Timestamp is not { } stamp ? ""
        : StartsDay && stamp.Day.Length > 0 ? $"{stamp.Day} {stamp.Clock}" : stamp.Clock;

    public string AccessibleName {
        get {
            var name = Destination.Time is { } time ? $"{Title}, {time}" : Title;
            if (Detail.Length > 0) name = $"{name}. {Detail}";
            return IsCurrent ? $"{name}. Reading here" : name;
        }
    }
}
