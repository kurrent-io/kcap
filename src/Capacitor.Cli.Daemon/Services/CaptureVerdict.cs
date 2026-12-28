namespace Capacitor.Cli.Daemon.Services;

/// <summary>What the daemon can tell, ahead of a hosted Claude session's hook, of whether the hook's capture gate takes
/// the session.</summary>
internal enum CaptureVerdict {
    /// <summary>The gate takes it, whatever the hook's repository detection comes back with.</summary>
    InScope,

    /// <summary>The gate refuses it, whatever the hook's repository detection comes back with.</summary>
    OutOfScope,

    /// <summary>The answer turns on what the hook detects, or the lists can't be read, so the hook decides.</summary>
    LeftToHook,
}
