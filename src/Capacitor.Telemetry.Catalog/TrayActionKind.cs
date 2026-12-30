namespace Capacitor.Telemetry.Catalog;

/// <summary>An item of the desktop app's tray menu.</summary>
public enum TrayActionKind {
    StopAgent, OpenInWeb, ReviewPending, OpenKcap, LaunchApprovals, PauseLaunches, ResumeLaunches, Settings,
    InstallCli, FinishSwitching, CheckUpdates, RestartToUpdate, QuitAndStopDaemon, Quit,
}

public static class TrayActionKinds {
    public static string Wire(this TrayActionKind action) => action switch {
        TrayActionKind.StopAgent         => "stop_agent",
        TrayActionKind.OpenInWeb         => "open_in_web",
        TrayActionKind.ReviewPending     => "review_pending",
        TrayActionKind.OpenKcap          => "open_kcap",
        TrayActionKind.LaunchApprovals   => "launch_approvals",
        TrayActionKind.PauseLaunches     => "pause_launches",
        TrayActionKind.ResumeLaunches    => "resume_launches",
        TrayActionKind.Settings          => "settings",
        TrayActionKind.InstallCli        => "install_cli",
        TrayActionKind.FinishSwitching   => "finish_switching",
        TrayActionKind.CheckUpdates      => "check_updates",
        TrayActionKind.RestartToUpdate   => "restart_to_update",
        TrayActionKind.QuitAndStopDaemon => "quit_and_stop_daemon",
        _                                => "quit",
    };
}
