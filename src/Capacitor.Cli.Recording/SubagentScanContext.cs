using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Recording;

/// <summary>What a vendor's subagent scan draws on from the recorder running it.</summary>
internal sealed record SubagentScanContext(
        IRecorderHost Host, ConfigRoot Config, ProfileContext Profiles, ICapacitorHttpClient Http, TimeProvider Time, Action<string> Log) {
    public string Url => Profiles.Resolution.ServerUrl!;

    public async Task<bool> PostSubagentStartAsync(
        string sessionId, string agentId, string agentType, string subFile, CancellationToken ct
    ) {
        try {
            using var client  = await Http.ForBackgroundAsync(ct);
            var       payload = SubagentHookPayloads.Start(sessionId, agentId, agentType, subFile);
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await client.PostWithRetryAsync($"{Url}/hooks/subagent-start", content, Time, ct: ct);

            return resp.IsSuccessStatusCode;
        } catch {
            return false;
        }
    }

    /// <summary>A link is retried on the next drain, so one attempt must not hold the drain up.</summary>
    static readonly TimeSpan LinkAttemptTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Names <paramref name="parentSessionId"/> as the session that spawned <paramref name="sessionId"/>.</summary>
    public async Task<SubagentLinkOutcome> PostSubagentLinkAsync(string sessionId, string parentSessionId, CancellationToken ct) {
        try {
            using var client  = await Http.ForBackgroundAsync(ct);
            var       payload = new JsonObject { ["session_id"] = sessionId, ["parent_session_id"] = parentSessionId };
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await client.PostWithRetryAsync($"{Url}/hooks/subagent-link", content, Time, LinkAttemptTimeout, ct);

            return resp.IsSuccessStatusCode                  ? SubagentLinkOutcome.Linked
                 : resp.StatusCode is HttpStatusCode.Conflict
                                   or HttpStatusCode.Unauthorized
                                   or HttpStatusCode.RequestTimeout
                                   or HttpStatusCode.TooManyRequests
                || (int)resp.StatusCode >= 500               ? SubagentLinkOutcome.NotYet
                 :                                             SubagentLinkOutcome.Refused;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            Log($"subagent-link POST failed for {sessionId}: {ex.Message}");

            return SubagentLinkOutcome.NotYet;
        }
    }
}
