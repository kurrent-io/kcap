using System.Runtime.InteropServices;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Codex;

internal static partial class CodexMxc {
    const string TestedVersion = "0.180.0";

    internal static bool Eligible(LauncherContext ctx) =>
        !ctx.IsReview && !ctx.IsReviewFlow && ctx.ResumeSessionId is null
        && ctx.Work != WorkLocation.BorrowedCwd && ctx.CodexPosture?.Sandbox != "danger-full-access";

    internal static void AddOverride(List<string> args, string? reason) {
        if (reason is not null)
            throw new InvalidOperationException($"Codex MXC is enabled. {reason} You can turn it off in Settings → Experimental.");
        args.AddRange(["-c", "windows.sandbox=\"mxc\""]);
    }

    internal static bool SupportsVersion(string? version) => CodexTransportDecision.MeetsFloor(version, TestedVersion);

    internal static string? Check(string? version, bool hostAvailable) {
        if (!hostAvailable) return "This Windows build lacks the MXC process security API. Check Windows Update.";
        if (!SupportsVersion(version))
            return $"Install stable Codex CLI {TestedVersion} or later to use MXC.";
        return null;
    }

    // Match the native ProcessContainer capability check in Microsoft's MXC SDK.
    internal static bool HostAvailable() {
        if (!OperatingSystem.IsWindows()) return false;
        try { return IsApiSetImplemented("api-win-appmodel-processmodel~securityenvironment") != 0; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    [LibraryImport("api-ms-win-core-apiquery-l2-1-0.dll", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int IsApiSetImplemented(string contract);
}
