using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Tests.Helpers;

/// <summary>
/// Shared precondition check for the telemetry capture helpers.
///
/// <para>An empty <c>TestSink</c> surfaces as an opaque <c>Sequence contains no elements</c> from
/// whatever <c>Single()</c> runs next, which says nothing about why. This asserts the precondition
/// at the point it is established and, when it fails, reports which of the independent reasons
/// applies.</para>
/// </summary>
public static class TelemetryTestGuards {
    /// <summary>Throws with a diagnosis if the facade came up off.</summary>
    public static void AssertEnabled(string command, ConfigRoot config, CliTelemetry telemetry) {
        if (telemetry.Enabled) return;

        var decision = TelemetrySettings.Resolve(TelemetryState.PersistedEnabled(config), telemetry.Host, telemetry.Unsaved);

        throw new InvalidOperationException(
            $"CliTelemetry did not enable after Start(\"{command}\").\n"
          + $"  resolver   = {decision.Enabled} (reason={decision.Reason})\n"
          + $"  host       = {telemetry.Host}\n"
          + $"  reportable = {CommandEvents.IsReportable(command)}\n"
          + $"  configRoot = {config.Directory}\n"
          + $"  DO_NOT_TRACK = {Env("DO_NOT_TRACK")}, KCAP_TELEMETRY = {Env("KCAP_TELEMETRY")}\n"
          + "Read it as: resolver=False -> an env var, a dev build, CI or the persisted flag disabled it; "
          + "reportable=False -> the command is denylisted; both True -> Start threw "
          + "internally and its catch disabled telemetry.");
    }

    static string Env(string name) =>
        Environment.GetEnvironmentVariable(name) is { } v ? $"'{v}'" : "(unset)";
}
