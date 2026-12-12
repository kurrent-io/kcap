using System.Runtime.InteropServices;
using Capacitor.App.Services;

namespace Capacitor.App.Platform.Windows;

/// <summary>
/// <c>current\kcap.exe</c>, which a shortcut, a task or a script can keep naming while the CLI itself sits in
/// <c>current\bin</c>. The install owns its own copies, so it keeps that path standing as a hard link to the
/// real binary: no extra bytes, the same file, its own name in <c>argv[0]</c>, and nothing written outside this
/// install.
/// </summary>
internal static partial class PreviousCliPath {
    /// <param name="appDirectory">The install's own directory, where <c>kcap-desktop.exe</c> sits.</param>
    /// <param name="createLink">Test seam for the filesystem; production asks Win32 for a hard link.</param>
    /// <param name="warn">Where a refusal goes. The old path is worth having, never worth a failed install.</param>
    internal static void Restore(string appDirectory, Func<string, string, bool>? createLink = null, Action<string>? warn = null) {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        var real      = Path.Combine(BundleLayout.CliDirectory(directory), CliResolver.BundledCliFileName);
        var previous  = Path.Combine(directory, CliResolver.BundledCliFileName);

        // Left alone for any other reason: a copy that still ships the file, or one that never had it.
        if (File.Exists(previous) || !File.Exists(real)) return;

        if ((createLink ?? HardLink)(real, previous)) return;
        (warn ?? Console.Error.WriteLine)($"could not keep {previous} pointing at {real}: no hard link was made");
    }

    static bool HardLink(string existing, string link) {
        try {
            return CreateHardLink(link, existing, 0);
        } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
            return false;
        }
    }

    /// <param name="existing">The file that stays; <paramref name="link"/> is the new name for it.</param>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string link, string existing, nint securityAttributes);
}
