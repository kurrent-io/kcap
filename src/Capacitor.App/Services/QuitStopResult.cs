namespace Capacitor.App.Services;

/// <param name="Stopped">True only once no daemon process is left; false when the stop failed or could not be confirmed.</param>
public sealed record QuitStopResult(bool Stopped, AgentsNotResuming NotResuming) {
    public static QuitStopResult Failed { get; } = new(false, AgentsNotResuming.None);
}
