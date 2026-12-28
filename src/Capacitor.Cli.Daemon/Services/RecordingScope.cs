namespace Capacitor.Cli.Daemon.Services;

/// <summary>What the capture scope leaves this daemon to do on its own.</summary>
/// <param name="Verdict">Whether a hook's capture gate takes a session in this working directory, as far as the daemon can
/// tell ahead of it. Only a session in scope is taken ahead of its hook.</param>
/// <param name="MayImport">Whether a source in this working directory may be marked for import. An import uploads the
/// transcript, so a source the scope refuses stays off the server that way too.</param>
internal sealed record RecordingScope(Func<string?, Task<CaptureVerdict>> Verdict, Func<string?, bool> MayImport) {
    public static readonly RecordingScope Open = new(static _ => Task.FromResult(CaptureVerdict.InScope), static _ => true);

    /// <summary>A config that can't be read may exclude anything: unknown lists are not absent lists. Nothing is decided
    /// about a source under this, and a config that reads at the next boot does.</summary>
    public static readonly RecordingScope Unknown = new(static _ => Task.FromResult(CaptureVerdict.LeftToHook), static _ => false) { Readable = false };

    public bool Readable { get; private init; } = true;
}
