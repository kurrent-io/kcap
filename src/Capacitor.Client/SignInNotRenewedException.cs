namespace Capacitor.Client;

/// The stored token expired and its refresh got no answer. Thrown in place of dialing without a bearer, which the
/// server would answer 401 and the lane would read as a refused sign-in.
public sealed class SignInNotRenewedException() : Exception("The sign-in couldn’t be renewed yet.");
