namespace Capacitor.Client;

/// Another work item the card points to, by the id it is keyed on and the title shown for it.
public sealed record WorkContextRef(string WorkItemId, string Title);
