using System.Net;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Remote.Models;

namespace Capacitor.App.Services;

/// Every project the server lists, for the rail's switcher, each saying whether the signed-in person is in it.
public static class ServerProjectsHttp {
    /// Null when the read says nothing (signed out, offline, a failed status), so the rail keeps what it shows.
    /// A tenant whose plan has no projects, or a server with none, answers an empty list.
    public static Func<CancellationToken, Task<IReadOnlyList<RailProject>?>> Reader(ICapacitorHttpClient? http, ProfileContext? profiles) => ct => Task.Run<IReadOnlyList<RailProject>?>(async () => {
        var serverUrl = profiles?.Resolution.ServerUrl;
        if (http is null || profiles is null || string.IsNullOrEmpty(serverUrl)) return null;
        try {
            var (client, status, _, _) = await http.ForWaitAsync(ct).ConfigureAwait(false);
            using (client) {
                if (status is not (AuthStatus.Ok or AuthStatus.NoAuthRequired)) return null;
                using var response = await client.GetAsync($"{serverUrl.TrimEnd('/')}/{ApiRoutes.Projects}", ct).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) return [];
                if (!response.IsSuccessStatusCode) return null;
                var rows = await response.Content.ReadFromJsonAsync(RemoteModelsJsonContext.Default.ListProjectSummaryDto, ct).ConfigureAwait(false);
                return rows is null ? null : Map(rows);
            }
        } catch (HttpRequestException) {
            return null;
        }
    }, ct);

    internal static IReadOnlyList<RailProject> Map(IEnumerable<ProjectSummaryDto> rows) =>
        [.. rows.Select(row => new RailProject(row.ProjectId, row.Name, row.RepoHashes, row.Slug, Joined: row.ViewerMembership is "owner" or "member"))];
}
