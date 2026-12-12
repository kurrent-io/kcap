namespace Capacitor.Cli.Services;

/// <summary>
/// A Scheduled Task and the wrapper its action runs, as an install over the same id found them: both are
/// needed back, because the registration is what makes the wrapper run at the next sign-in.
/// </summary>
sealed record WindowsTaskUnitSnapshot(string WrapperPath, string Wrapper, string TaskXml) : IUnitCapture;
