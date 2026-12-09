using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.App.Services;

/// <summary>What the app's telemetry takes from the profile it starts on: the server that decides the org group and
/// edition, and the host its events go to.</summary>
internal sealed record DesktopTelemetryProfile(string? ServerUrl, string? ProfileName, string Endpoint, TelemetryEdition Edition) {
    public static DesktopTelemetryProfile Default { get; } = new(null, null, HostsSettings.DefaultTelemetry, TelemetryEdition.None);

    /// <summary>Resolves the profile the way the CLI does; one that cannot be read leaves the defaults, because telemetry
    /// setup must never stop the app starting.</summary>
    public static DesktopTelemetryProfile Resolve(ConfigRoot root, ProfileOverrides env, LocalRoot local) {
        try {
            if (!ConfigMutator.TryLoadPure(AppConfig.GetConfigPath(root), out var config)) return Default;

            var endpoints = LocalEndpoints.Read(local);
            var resolved  = new ProfileResolver(
                config, cliServerUrl: null, env.Url, env.Profile,
                repoConfig: null, repoRemoteUrls: [], repoPath: null, endpoints).Resolve();
            var context   = new ProfileContext(resolved, config);
            var serverUrl = resolved.ServerUrl;

            return new(
                serverUrl,
                context.Name,
                HostsSettings.EffectiveTelemetry(context.Effective?.Hosts),
                ServerEditions.For(serverUrl, endpoints));
        } catch {
            return Default;
        }
    }
}
