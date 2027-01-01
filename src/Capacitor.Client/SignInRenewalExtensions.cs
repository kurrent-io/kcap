using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Client;

static class SignInRenewalExtensions {
    /// The waiting verb for a call whose Unauthorized signs the app out. A refresh that got no answer throws, so the
    /// caller's own failure path reports a missed call rather than a refused sign-in.
    public static async Task<AuthAttempt> ForWaitOrThrowAsync(this ICapacitorHttpClient http, CancellationToken ct) {
        var attempt = await http.ForWaitAsync(ct).ConfigureAwait(false);
        if (!attempt.RefreshUnanswered) return attempt;

        attempt.Client.Dispose();
        throw new SignInNotRenewedException();
    }

    /// The same for the response: the token can also expire between the lookup and the send.
    public static void ThrowIfSignInNotRenewed(this HttpResponseMessage response) {
        if (response.IsRefreshUnanswered()) throw new SignInNotRenewedException();
    }
}
