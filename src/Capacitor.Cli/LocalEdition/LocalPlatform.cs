using System.Runtime.InteropServices;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalEdition;

namespace Capacitor.Cli.LocalEdition;

/// <summary>The facts about this machine the preflight decides on, behind a record so tests cover the matrix.</summary>
sealed record LocalPlatform(bool IsMacOS, bool IsLinux, bool IsMusl, Architecture Arch) {
    public bool IsWindows { get; init; }

    public static LocalPlatform Current() =>
        new(OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(), OperatingSystem.IsLinux() && RuntimeRid.IsMusl(), RuntimeInformation.ProcessArchitecture) {
            IsWindows = OperatingSystem.IsWindows(),
        };

    public const string Unsupported = "The local edition runs on Apple silicon Macs, x64 Windows and x64 Linux for now.";

    public bool SupportsLocalEdition => LocalBundleTargets.Has(Rid);

    public OSPlatform Os => IsWindows ? OSPlatform.Windows : IsLinux ? OSPlatform.Linux : OSPlatform.OSX;

    /// <summary>The runtime identifier a bundle for this machine is published under.</summary>
    public string Rid => $"{RidOs}-{Arch.ToString().ToLowerInvariant()}";

    string RidOs => this switch {
        { IsWindows: true }             => "win",
        { IsMacOS: true }               => "osx",
        { IsLinux: true, IsMusl: true } => "linux-musl",
        { IsLinux: true }               => "linux",
        _                               => "unknown",
    };
}
