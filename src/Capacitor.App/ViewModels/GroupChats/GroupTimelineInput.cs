using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// <param name="Entries">The group's log in cursor order.</param>
/// <param name="Sessions">Every linked session id to its lines, in stream order.</param>
public sealed record GroupTimelineInput(
    GroupChatDetailDto Detail,
    IReadOnlyList<GroupChatEntryDto> Entries,
    IReadOnlyDictionary<string, IReadOnlyList<ProjectedLine>> Sessions);
