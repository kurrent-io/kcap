namespace Capacitor.Cli.Daemon.Services;

/// <summary>A hosted Claude launch as this daemon records it.</summary>
/// <param name="Claimed">Taken ahead of the process. Otherwise the process's hook decides, and a session it hands over is
/// recorded from then on.</param>
/// <param name="InputLog">What the process's runtime writes the messages it pastes to.</param>
internal sealed record LaunchRecording(RecordedSource Source, bool Claimed, InputLog InputLog);
