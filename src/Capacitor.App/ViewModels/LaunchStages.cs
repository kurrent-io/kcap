namespace Capacitor.App.ViewModels;

/// Display text for a launch the daemon has not published yet. The stage vocabulary is each
/// runtime's own and open, so anything unnamed here is still rendered rather than dropped.
public static class LaunchStages {
    /// <summary>Null until the runtime reports a stage; PTY launches never report one.</summary>
    public static string? Label(string? stage) => stage switch {
        null or "" => null,
        "spawned" => "Process started",
        "initialized" => "Initialized",
        "session_created" => "Session created",
        "model_set" => "Model set",
        "thread_started" => "Thread started",
        "thread_resumed" => "Thread resumed",
        _ => Humanize(stage),
    };

    public static string StartingText(string vendor, string? stage) =>
        Label(stage) is { } label ? $"Starting {VendorLabel(vendor)} · {label}" : $"Starting {VendorLabel(vendor)}";

    /// <summary>The harness's own name; only a vendor this build has never heard of falls back to its token.</summary>
    internal static string VendorLabel(string vendor) =>
        vendor.Length == 0 ? "agent"
      : HostedHarnessCatalog.LabelFor(vendor) is var label && label != vendor ? label
      : char.ToUpperInvariant(vendor[0]) + vendor[1..];

    static string Humanize(string stage) {
        var text = stage.Replace('_', ' ').Replace('-', ' ').Trim();
        return text.Length == 0 ? "Starting" : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
