using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;

namespace Capacitor.Telemetry.Catalog;

/// <summary>Every event and property the payload may carry. Anything it does not declare is dropped before sending.</summary>
public sealed class TelemetryCatalog(IReadOnlyList<PropertySpec> shared, IReadOnlyList<EventSpec> events) {
    /// <summary>What a server's analytics config names when it accepts relayed CLI and desktop events; the phone's catalog is "1".</summary>
    public const string Version = "cli.1";

    const string WebDeviceId = "^[A-Za-z0-9_-]{1,64}$";

    public static TelemetryCatalog Current { get; } = new(
        [
            Enum("source", "Which client sent the event.", "cli", "desktop"),
            new("app_version", PropertyKind.Id, Pattern: @"^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(-[0-9A-Za-z.-]{1,40})?$",
                Description: "The client's release version, without build metadata."),
            Enum("build_channel", "Whether the client is a release or a prerelease build.", "release", "prerelease"),
            Enum("os", "The operating system.", "windows", "macos", "linux"),
            new("os_major", PropertyKind.Int, Min: 0, Max: 999, Description: "The operating system's major version."),
            Enum("arch", "The process architecture.", "x64", "arm64", "x86", "arm"),
            Enum("edition", "The edition of the server the client talks to.", "cloud", "self_hosted", "local", "none"),
            new("logged_in", PropertyKind.Bool, Description: "Whether the client holds a token for its server."),
            new("is_ci", PropertyKind.Bool, Description: "Whether the client runs in CI."),
            new("is_headless", PropertyKind.Bool, Description: "Whether the client runs without a display."),
            new("install_id", PropertyKind.Id, Pattern: "^[0-9a-f]{32}$",
                Description: "A stable random id per machine and config directory; never reset."),
            new("org", PropertyKind.Id, Pattern: "^[a-z0-9][a-z0-9-]{0,62}$",
                Description: "The tenant slug of a *.kcap.ai server, also sent as the organization group."),
            new("join_id", PropertyKind.Id, Pattern: "^[0-9a-f]{32}$",
                Description: "The key that joins a setup or login run to its browser visit."),
            Enum("site_variant", "The website variant the browser visit saw.", "legacy", "redesign"),
            new("web_device_id_capacitor", PropertyKind.Id, Pattern: WebDeviceId,
                Description: "The browser's device id on the product site."),
            new("web_device_id_www", PropertyKind.Id, Pattern: WebDeviceId,
                Description: "The browser's device id on the marketing site."),
        ],
        [
            FirstRunEvent.Spec,
            SetupStartedEvent.Spec, SetupStepViewedEvent.Spec, SetupEditionOfferedEvent.Spec, SetupEditionChosenEvent.Spec,
            SetupLocalInstallFinishedEvent.Spec, SetupSigninStartedEvent.Spec, SetupSigninFinishedEvent.Spec,
            SetupWorkspaceOfferedEvent.Spec, SetupWorkspaceAnsweredEvent.Spec, SetupWorkspaceFinishedEvent.Spec,
            SetupDaemonFinishedEvent.Spec, SetupFinishedEvent.Spec,
            CliCommandRanEvent.Spec,
            McpToolsDailyEvent.Spec,
            AppOpenedEvent.Spec, TabViewedEvent.Spec, AgentAttachedEvent.Spec, TranscriptToolUsedEvent.Spec,
            SettingsChangedEvent.Spec, TrayActionEvent.Spec,
            UsageDataSwitchedEvent.Spec,
        ]);

    readonly FrozenDictionary<string, EventSpec> _events = events.ToFrozenDictionary(e => e.Name, StringComparer.Ordinal);

    readonly FrozenDictionary<string, PropertySpec> _shared = shared.ToFrozenDictionary(p => p.Name, StringComparer.Ordinal);

    public IReadOnlyList<PropertySpec> Shared => shared;

    public IReadOnlyList<EventSpec> Events => events;

    public bool TryGet(string name, [MaybeNullWhen(false)] out EventSpec spec) => _events.TryGetValue(name, out spec);

    /// <summary>The declaration of <paramref name="name"/> on <paramref name="spec"/>, or the shared one.</summary>
    public PropertySpec? Property(EventSpec spec, string name) =>
        spec.Properties.FirstOrDefault(p => p.Name == name) ?? _shared.GetValueOrDefault(name);

    static PropertySpec Enum(string name, string description, params string[] values) =>
        new(name, PropertyKind.Enum, [.. values, "other"], Description: description);
}
