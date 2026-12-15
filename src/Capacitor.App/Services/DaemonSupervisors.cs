namespace Capacitor.App.Services;

/// The supervisor words `kcap service status --json` reports for a Windows daemon. The literals are
/// the CLI's; the app reads them to say what keeps the daemon running.
public static class DaemonSupervisors {
    public const string WindowsService = "windows_service";
    public const string ScheduledTask  = "windows_scheduled_task";

    public static bool IsScheduledTask(string? supervisor) => supervisor == ScheduledTask;
}
