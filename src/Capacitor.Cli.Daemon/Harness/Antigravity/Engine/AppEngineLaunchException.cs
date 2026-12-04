using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>The app engine could not be brought to a state that takes a turn. <see cref="Details"/> carries what support needs.</summary>
internal sealed class AppEngineLaunchException(string code, string summary, string details)
    : InvalidOperationException($"{code}: {summary}"), ILaunchFailureDetails {
    public string Code    { get; } = code;
    public string Details { get; } = details;
}
