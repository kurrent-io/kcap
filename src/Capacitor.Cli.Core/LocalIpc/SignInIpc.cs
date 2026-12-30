namespace Capacitor.Cli.Core.LocalIpc;

/// The one-shot sign-in consent: the user chose to sign a lapsed Claude back in from the chat.
public static class SignInIpc {
    /// Advertised by a daemon that answers <see cref="FrameType.SignInConsent"/>.
    public const string Capability = "sign-in/1";

    // The words a <see cref="FrameType.SignInConsentAck"/> carries.
    public const string Sent       = "sent";
    public const string NotWaiting = "not_waiting";
    public const string Unknown    = "unknown";
}
