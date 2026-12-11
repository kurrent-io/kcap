using Lucide.Avalonia;

namespace Capacitor.App.ViewModels.Pages.WorkItemsPage;

/// <summary>One work item as a row of the Work items page list.</summary>
public sealed record WorkItemsPageRow {
    /// <summary>The id of the work item the row opens.</summary>
    public required string WorkItemId { get; init; }

    /// <summary>The work item's title.</summary>
    public required string Title { get; init; }

    /// <summary>The parts done out of the total, when it has parts, and its session count.</summary>
    public required string Subtitle { get; init; }

    /// <summary>The work item's status, which picks the row's icon.</summary>
    public required WorkStatus Status { get; init; }

    /// <summary>The first few people who worked on the item, for its avatar stack.</summary>
    public required IReadOnlyList<WorkItemsPageRowPerson> People { get; init; }

    /// <summary>The icon for <see cref="Status"/>.</summary>
    public LucideIconKind Icon => Status.Icon();
}
