namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A desktop setting a user can change. The usage-data switch is not one of them.</summary>
public enum SettingId {
    Capacity, AutoResume, DaemonName, NotifyPermissions, NotifyQuestions, NotifyIdle, DefaultVisibility, CaptureRepos,
    CapturePaths, GrokBot, ExperimentalCodexAppServer, ExperimentalInAppPages, ExperimentalLauncherNextWork,
    ExperimentalChatMarks, ExperimentalSimplifiedSidebar, UiScale, ColorScheme, LookAndFeel, Density, ReadingFont,
    HighContrast, ReduceMotion, BackgroundMode, ImportOutcomes, BackgroundLimit, BetaUpdates,
}

public static class SettingIds {
    public static string Wire(this SettingId setting) => setting switch {
        SettingId.Capacity                      => "capacity",
        SettingId.AutoResume                    => "auto_resume",
        SettingId.DaemonName                    => "daemon_name",
        SettingId.NotifyPermissions             => "notify_permissions",
        SettingId.NotifyQuestions               => "notify_questions",
        SettingId.NotifyIdle                    => "notify_idle",
        SettingId.DefaultVisibility             => "default_visibility",
        SettingId.CaptureRepos                  => "capture_repos",
        SettingId.CapturePaths                  => "capture_paths",
        SettingId.GrokBot                       => "grok_bot",
        SettingId.ExperimentalCodexAppServer    => "experimental_codex_app_server",
        SettingId.ExperimentalInAppPages        => "experimental_in_app_pages",
        SettingId.ExperimentalLauncherNextWork  => "experimental_launcher_next_work",
        SettingId.ExperimentalChatMarks         => "experimental_chat_marks",
        SettingId.ExperimentalSimplifiedSidebar => "experimental_simplified_sidebar",
        SettingId.UiScale                       => "ui_scale",
        SettingId.ColorScheme                   => "color_scheme",
        SettingId.LookAndFeel                   => "look_and_feel",
        SettingId.Density                       => "density",
        SettingId.ReadingFont                   => "reading_font",
        SettingId.HighContrast                  => "high_contrast",
        SettingId.ReduceMotion                  => "reduce_motion",
        SettingId.BackgroundMode                => "background_mode",
        SettingId.ImportOutcomes                => "import_outcomes",
        SettingId.BackgroundLimit               => "background_limit",
        _                                       => "beta_updates",
    };

    /// <summary>The setting behind an experimental feature's id, or null for one outside the list.</summary>
    public static SettingId? Experimental(string featureId) => featureId switch {
        "codex-app-server"   => SettingId.ExperimentalCodexAppServer,
        "in-app-pages"       => SettingId.ExperimentalInAppPages,
        "launcher-next-work" => SettingId.ExperimentalLauncherNextWork,
        "chat-marks"         => SettingId.ExperimentalChatMarks,
        "simplified-sidebar" => SettingId.ExperimentalSimplifiedSidebar,
        _                    => null,
    };
}
