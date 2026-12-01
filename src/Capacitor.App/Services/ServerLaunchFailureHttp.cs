using System.Net.Http.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Remote.Models;

namespace Capacitor.App.Services;

public static class ServerLaunchFailureHttp {
    /// Null for every answer but a body with details: a 404 is how the server says there are none, or
    /// that the caller did not launch the agent, or that it predates the endpoint. Nothing reaches the
    /// caller as an exception, since the banner it feeds must render without it.
    public static Func<string, CancellationToken, Task<string?>> Details(
            ICapacitorHttpClient? http, ProfileContext? profiles) => async (agentId, ct) => {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || string.IsNullOrEmpty(serverUrl)) return null;
        try {
            var (client, status, _, _) = await http.ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return null;
                using var response = await client.GetAsync($"{serverUrl.TrimEnd('/')}/{ApiRoutes.LaunchFailure(agentId)}", ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                var body = await response.Content.ReadFromJsonAsync(RemoteModelsJsonContext.Default.LaunchFailureDetailsDto, ct).ConfigureAwait(false);
                return body?.Details;
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception e) {
            Console.Error.WriteLine($"kcap: could not read a launch failure's details: {e.GetType().Name}");
            return null;
        }
    };
}
