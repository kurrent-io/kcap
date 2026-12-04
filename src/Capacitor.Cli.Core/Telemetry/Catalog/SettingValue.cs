namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A value a bool or closed-choice setting can take; numbers, names and lists send none.</summary>
public enum SettingValue {
    On, Off, Light, Dark, Auto, Classic, Modern, Comfortable, Compact, Inter, Monospace, LocalAgent, Provider, None,
    Private, Project, OrgPublic, Public, Other,
}

public static class SettingValues {
    public static SettingValue Of(bool on) => on ? SettingValue.On : SettingValue.Off;

    /// <summary>A sharing audience as the profile spells it.</summary>
    public static SettingValue Visibility(string? visibility) => visibility switch {
        "private"    => SettingValue.Private,
        "project"    => SettingValue.Project,
        "org_public" => SettingValue.OrgPublic,
        "public"     => SettingValue.Public,
        _            => SettingValue.Other,
    };

    public static string Wire(this SettingValue value) => value switch {
        SettingValue.On          => "on",
        SettingValue.Off         => "off",
        SettingValue.Light       => "light",
        SettingValue.Dark        => "dark",
        SettingValue.Auto        => "auto",
        SettingValue.Classic     => "classic",
        SettingValue.Modern      => "modern",
        SettingValue.Comfortable => "comfortable",
        SettingValue.Compact     => "compact",
        SettingValue.Inter       => "inter",
        SettingValue.Monospace   => "monospace",
        SettingValue.LocalAgent  => "local_agent",
        SettingValue.Provider    => "provider",
        SettingValue.None        => "none",
        SettingValue.Private     => "private",
        SettingValue.Project     => "project",
        SettingValue.OrgPublic   => "org_public",
        SettingValue.Public      => "public",
        _                        => "other",
    };
}
