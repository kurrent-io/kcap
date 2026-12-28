using System.Diagnostics;
using System.Reflection;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Tests.Helpers;

/// <summary>
/// Starts the built <c>kcap</c> binary from its own output directory, which this project
/// stamps in at compile time, or the one in the directory <see cref="BinariesVar"/> names. Both contexts are required rather than optional: a child inherits
/// nothing in-process, and unpinned it finds the real daemons and config directories.
///
/// <para>Server selection is cleared for the same reason it is pinned: the child resolves
/// <c>KCAP_URL</c> and <c>KCAP_PROFILE</c> at its own composition root, so a value exported by
/// whoever ran the suite would aim it at a server the test never named. Cleared rather than
/// pinned, because a caller that wants one sets it on the returned info.</para>
///
/// <para>Telemetry is forced off: each spawn has a fresh config directory, so a live child would
/// send real events under a new device id every run.</para>
/// </summary>
public static class KcapProcess {
    /// <summary>An absolute directory holding a published <c>kcap</c> and <c>kcap-daemon</c> to run instead of the built
    /// ones, for a check of the binaries that ship.</summary>
    public const string BinariesVar = "KCAP_TEST_BINARIES";

    static readonly string? Published = Environment.GetEnvironmentVariable(BinariesVar) is { Length: > 0 } directory ? directory : null;

    public static bool RunsPublished => Published is not null;

    public static string BinaryPath { get; } = Executable(
        Published ?? typeof(KcapProcess).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "KcapBinaryDir").Value!,
        "kcap");

    static string Executable(string directory, string name) => Path.Combine(directory, OperatingSystem.IsWindows() ? $"{name}.exe" : name);

    /// <summary>The caller adds its own working directory and environment.</summary>
    public static ProcessStartInfo StartInfo(DaemonStore store, ConfigRoot config, params ReadOnlySpan<string> args) =>
        Pinned(BinaryPath, store, config, args);

    /// <summary>As <see cref="StartInfo"/>, for <c>kcap-daemon</c>.</summary>
    /// <param name="built">The daemon's own output directory, which the calling suite stamps in: a test project's output
    /// leaves out what the daemon needs and the test host's framework has.</param>
    public static ProcessStartInfo DaemonStartInfo(string built, DaemonStore store, ConfigRoot config, params ReadOnlySpan<string> args) =>
        Pinned(Executable(Published ?? built, "kcap-daemon"), store, config, args);

    static ProcessStartInfo Pinned(string binary, DaemonStore store, ConfigRoot config, ReadOnlySpan<string> args) {
        var psi = new ProcessStartInfo(binary) {
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };

        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment[DaemonStore.DaemonsDirEnvVar] = store.Directory;
        psi.Environment[ConfigRoot.ConfigDirEnvVar]   = config.Directory;
        psi.Environment["KCAP_TELEMETRY"]             = "0";
        psi.Environment.Remove(ProfileOverrides.UrlVar);
        psi.Environment.Remove(ProfileOverrides.ProfileVar);

        return psi;
    }
}
