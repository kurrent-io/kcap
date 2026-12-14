using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Claude;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The steering socket's routes. The kcap-steering mod calls every one but <c>/permission</c> and <c>/settled</c>, which
/// the session's hooks call. A body that is not what a route takes is answered 400 <c>invalid_request</c>; every other
/// answer is 200, except <c>/next</c> with nothing to hand over, which is 204, and a report the daemon could not save,
/// which is 503 <c>not_saved</c>: the mod keeps a report through any 5xx and sends it again.
/// </summary>
/// <param name="permissions">Absent, every prompt is handed back to its terminal.</param>
internal sealed class SteeringRoutes(ModAttachments attachments, LocalPermissionBridge? permissions = null) {
    static readonly byte[] Done = "{}"u8.ToArray();

    static readonly SteeringHttpResponse Invalid = SteeringHttpResponse.Error(400, "invalid_request");

    static readonly SteeringHttpResponse NotSaved = SteeringHttpResponse.Error(503, "not_saved");

    /// <summary>A process key is <c>pid:start time</c> as the mod builds it: printable, and short.</summary>
    const int MaxProcessKey = 256;

    const int MaxReason = 100;

    /// <summary>A control is a token the server knows by name, so a mod declares a few, each short.</summary>
    const int MaxControls = 16, MaxControl = 32;

    /// <summary>How many prompts may wait here at once: half the socket's connections, so the mods' polls always find
    /// one.</summary>
    internal const int MaxHeldPrompts = 8;

    static readonly SteeringHttpResponse NotTaken = Json(new SteeringPermissionReply(false), SteeringJsonContext.Default.SteeringPermissionReply);

    int _held;

    public IReadOnlyDictionary<string, Func<SteeringHttpRequest, CancellationToken, Task<SteeringHttpResponse>>> Table() =>
        new Dictionary<string, Func<SteeringHttpRequest, CancellationToken, Task<SteeringHttpResponse>>>(StringComparer.Ordinal) {
            ["/attach"]      = AttachAsync,
            ["/next"]        = NextAsync,
            ["/link"]        = LinkAsync,
            ["/undelivered"] = UndeliveredAsync,
            ["/detach"]      = DetachAsync,
            ["/interrupted"] = InterruptedAsync,
            ["/permission"]  = PermissionAsync,
            ["/settled"]     = SettledAsync,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    async Task<SteeringHttpResponse> AttachAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringAttachRequest) is not { SessionId: { } session, ProcessKey: { } process } body
         || !Guid.TryParse(session, out _) || !IsProcessKey(process)
         || body.ReplacesAgentId is { } replaces && !ModAttachments.IsAgentId(replaces)
         || body.Controls is { } controls && (controls.Length > MaxControls || !controls.All(IsControl)))
            return Invalid;

        var interrupts = body.Controls?.Contains(AttachedAgentControls.Interrupt) == true;

        return Json(await attachments.AttachAsync(session, process, body.ReplacesAgentId, ct, interrupts), SteeringJsonContext.Default.SteeringAttachReply);
    }

    async Task<SteeringHttpResponse> NextAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringNextRequest) is not { AgentId: { } agentId, ProcessKey: { } process } body
         || !ModAttachments.IsAgentId(agentId) || !IsProcessKey(process) || !IsTurnId(body.TurnId))
            return Invalid;

        Guid? outstanding = null;

        if (body.Outstanding is { } held) {
            if (!Guid.TryParse(held, out var id)) return Invalid;

            outstanding = id;
        }

        if (await attachments.NextAsync(agentId, process, body.Idle, outstanding, body.TurnId) is not { } reply) return new SteeringHttpResponse(204, []);

        var answer = Json(reply, SteeringJsonContext.Default.SteeringNextReply);

        return reply.DispatchId is { } handedOver
            ? answer with { Written = () => attachments.HandoverWritten(Guid.Parse(handedOver)) }
            : answer;
    }

    Task<SteeringHttpResponse> LinkAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringLinkRequest) is not { AgentId: { } agentId, DispatchId: { } dispatch, SessionId: { } session, RowUuid: { } row } body
         || !ModAttachments.IsAgentId(agentId) || !Guid.TryParse(session, out _)
         || !Guid.TryParse(dispatch, out var dispatchId) || dispatchId == Guid.Empty
         || !Guid.TryParse(row, out var rowUuid) || rowUuid == Guid.Empty
         || body.ProcessKey is { } process && !IsProcessKey(process))
            return Task.FromResult(Invalid);

        return Task.FromResult(attachments.Link(agentId, body.ProcessKey, dispatchId, session, rowUuid) ? new SteeringHttpResponse(200, Done) : NotSaved);
    }

    Task<SteeringHttpResponse> UndeliveredAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringUndeliveredRequest) is not { AgentId: { } agentId, DispatchId: { } dispatch, Outcome: "rejected" or "unconfirmed", Reason: { } reason } body
         || !ModAttachments.IsAgentId(agentId) || !IsReason(reason)
         || !Guid.TryParse(dispatch, out var dispatchId) || dispatchId == Guid.Empty
         || body.ProcessKey is { } process && !IsProcessKey(process))
            return Task.FromResult(Invalid);

        return Task.FromResult(
            attachments.Undelivered(agentId, body.ProcessKey, dispatchId, rejected: body.Outcome == "rejected", reason) ? new SteeringHttpResponse(200, Done) : NotSaved);
    }

    async Task<SteeringHttpResponse> DetachAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringDetachRequest) is not { AgentId: { } agentId } body
         || !ModAttachments.IsAgentId(agentId)
         || body.ProcessKey is { } process && !IsProcessKey(process))
            return Invalid;

        await attachments.DetachAsync(agentId, body.ProcessKey);

        return new SteeringHttpResponse(200, Done);
    }

    /// <summary>What the mod made of an interrupt its poll carried: a turn it aborted takes the prompts held in it.</summary>
    Task<SteeringHttpResponse> InterruptedAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (Read(request, SteeringJsonContext.Default.SteeringInterruptedRequest) is not {
                AgentId: { } agentId, ProcessKey: { } process,
                Outcome: SteeringInterruptedRequest.Aborted or SteeringInterruptedRequest.NoTurn } body
         || !ModAttachments.IsAgentId(agentId) || !IsProcessKey(process) || !IsTurnId(body.TurnId))
            return Task.FromResult(Invalid);

        attachments.Interrupted(agentId, process, aborted: body.Outcome == SteeringInterruptedRequest.Aborted, body.TurnId);

        return Task.FromResult(new SteeringHttpResponse(200, Done));
    }

    /// <summary>Holds the prompt while the hook waits, when the session's owner may answer it remotely; the hook going
    /// away withdraws it.</summary>
    async Task<SteeringHttpResponse> PermissionAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (ReadHook(request) is not var (body, canonical)) return Invalid;

        if (permissions is null || attachments.SteeredBy(canonical) is not (var agentId, var processKey)) return NotTaken;

        if (Interlocked.Increment(ref _held) > MaxHeldPrompts) {
            Interlocked.Decrement(ref _held);

            return NotTaken;
        }

        try {
            var (taken, output) = await permissions.HoldSteeredAsync(agentId, canonical, body,
                () => attachments.SteersAs(agentId, processKey), () => attachments.HoldsAs(agentId, processKey), request.Closed, ct);

            return Json(new SteeringPermissionReply(taken, output is null ? null : JsonElement.Parse(output)),
                SteeringJsonContext.Default.SteeringPermissionReply);
        } finally {
            Interlocked.Decrement(ref _held);
        }
    }

    /// <summary>The session's hook reporting a finished call, or with no call a finished turn: what the daemon held for it
    /// was answered at the terminal.</summary>
    Task<SteeringHttpResponse> SettledAsync(SteeringHttpRequest request, CancellationToken ct) {
        if (ReadHook(request) is not var (body, canonical) || LocalPermissionBridge.ReadToolSettled(body, canonical) is not { } notice)
            return Task.FromResult(Invalid);

        permissions?.SettleSteered(ModAttachments.AgentIdFor(canonical), notice);

        return Task.FromResult(new SteeringHttpResponse(200, Done));
    }

    /// <summary>A hook's body, in the hosted bridge's snake_case shape, with its session's canonical id.</summary>
    static (JsonObject Body, string Canonical)? ReadHook(SteeringHttpRequest request) {
        try {
            return JsonNode.Parse(request.Body) is JsonObject body && body["session_id"] is JsonValue session && session.TryGetValue<string>(out var id)
                && PermissionWire.Canonical(id) is { } canonical
                ? (body, canonical)
                : null;
        } catch (JsonException) {
            return null;
        }
    }

    static T? Read<T>(SteeringHttpRequest request, JsonTypeInfo<T> type) where T : class {
        try {
            return JsonSerializer.Deserialize(request.Body, type);
        } catch (JsonException) {
            return null;
        }
    }

    static SteeringHttpResponse Json<T>(T reply, JsonTypeInfo<T> type) => new(200, JsonSerializer.SerializeToUtf8Bytes(reply, type));

    static bool IsProcessKey(string key) => key.Length is > 0 and <= MaxProcessKey && key.All(c => c is >= ' ' and <= '~');

    static bool IsTurnId(string? turnId) => turnId is null || IsProcessKey(turnId);

    static bool IsControl(string? control) =>
        control is { Length: > 0 and <= MaxControl } && control.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    static bool IsReason(string reason) =>
        reason.Length is > 0 and <= MaxReason && reason.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}
