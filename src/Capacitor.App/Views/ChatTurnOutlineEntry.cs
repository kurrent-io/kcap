using System.Globalization;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// A turn in the outline, or with no destination, the action that loads earlier history. The first entry of
/// each day names that day beside its time.
internal sealed record ChatTurnOutlineEntry(ChatTurnDestination? Destination, bool IsCurrent = false, bool StartsDay = false) {
    public bool LoadsEarlier => Destination is null;
    public string Title => Destination?.Title ?? "Load earlier history";
    public string Detail => Destination?.Detail ?? "";

    /// A prompt's number, which the row shows beside its words; other destinations, and prompts while earlier
    /// history is not loaded, show none.
    public string Number => Destination is { Row: UserTurnItem { IsUndelivered: false }, Number: > 0, Numbered: true } destination
        ? destination.Number.ToString(CultureInfo.CurrentCulture) : "";

    /// A prompt's own words lead its row; any other destination is named by its kind first.
    public string Summary => Destination switch {
        null => Title,
        { Row: UserTurnItem { IsUndelivered: false } } destination => destination.Detail,
        { Detail.Length: 0 } destination => destination.Title,
        { } destination => $"{destination.Title} · {destination.Detail}",
    };

    public string When => Destination?.Timestamp is not { } stamp ? ""
        : StartsDay && stamp.Day.Length > 0 ? $"{stamp.Day} {stamp.Clock}" : stamp.Clock;

    public string AccessibleName {
        get {
            var name = Destination?.Time is { } time ? $"{Title}, {time}" : Title;
            if (Detail.Length > 0) name = $"{name}. {Detail}";
            return IsCurrent ? $"{name}. Reading here" : name;
        }
    }
}
