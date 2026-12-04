using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Cli.Core.Handoff;

namespace Capacitor.Cli.Core.LocalIpc;

/// Status: "stopped" | "failed" | "skipped", or "error" for a daemon rejection or missing target.
/// Error carries the display text; Ok is true only for "stopped".
public sealed record StopAgentResult(bool Ok, string Status, string? Error);

/// The SendTextAck's four members verbatim; Reason is "transport" when the exchange itself failed.
public sealed record SendTextResult(bool Ok, string? Reason, string? Error, string? Outcome);

/// Reason ∈ daemon_unreachable | daemon_rejected | unexpected_reply | timed_out (stable
/// identifiers, not user copy).
public sealed class LocalControlOpsException(string reason, string message) : Exception(message) {
    public string Reason { get; } = reason;
}

public interface ILocalControlOps {
    Task<StopAgentResult>  StopAgentAsync(string agentId, bool force, CancellationToken ct);
    Task<ConsentPolicyDto> GetConsentPolicyAsync(CancellationToken ct);
    Task<ConsentAckDto>    PutConsentPolicyAsync(ConsentPolicyDto policy, CancellationToken ct);
    Task<ConsentAckDto>    PutConsentPolicyV2Async(ConsentPolicyPutV2Dto put, CancellationToken ct);
    Task<ConsentAckDto>    ResolveConsentAsync(ConsentResolveDto resolve, CancellationToken ct);
    Task<PermissionAckDto> ResolvePermissionAsync(PermissionResolveDto resolve, CancellationToken ct);
    Task<SendTextResult>   SendTextAsync(string agentId, string text, CancellationToken ct);
    /// <summary>Compacts an agent's context: acknowledged once the runtime has the request, refused while a prompt is
    /// open or an earlier compaction runs. Only for a daemon advertising <see cref="InputWire.CompactCapability"/>.</summary>
    Task<SendTextResult>   CompactAsync(string agentId, CancellationToken ct) =>
        Task.FromResult(new SendTextResult(false, SendTextReasons.CompactionUnsupported, "this daemon does not compact", null));
    Task<SendTextResult>   SendTextWithAttachmentsAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct);
    /// One of the <see cref="SignInIpc"/> words. Daemons that predate the consent never answer it, so the default is unknown.
    Task<string> ConfirmSignInAsync(string agentId, CancellationToken ct) => Task.FromResult(SignInIpc.Unknown);
    Task<DaemonSettingsAckDto> PutDaemonSettingsAsync(DaemonSettingsPutDto put, CancellationToken ct);
    /// Transport failure is returned as Ok=false with SessionRenameReasons.Transport, never thrown.
    Task<SessionRenameAckDto> RenameSessionAsync(SessionRenameDto rename, CancellationToken ct);
    /// Null when the request or the reply never crossed the socket.
    Task<HandoffProbeReplyDto?> ProbeHandoffAsync(HandoffProbeRequestDto request, CancellationToken ct);
    /// Null when the daemon keeps no outcome for the session, or the exchange failed.
    Task<HandoffOutcomeDto?> ReadHandoffOutcomeAsync(string sessionId, CancellationToken ct);
    /// Null when the request or the reply never crossed the socket.
    Task<ResumeProbeReplyDto?> ProbeResumeAsync(ResumeProbeRequestDto request, CancellationToken ct);
    /// Empty when the agent reported none or the exchange failed.
    Task<IReadOnlyList<HostedAgentCommand>> ListCommandsAsync(string agentId, CancellationToken ct);

    /// <summary>Goes only to a daemon advertising <see cref="AgentLookupIpc.Capability"/>.</summary>
    Task<CommandsQueryReplyDto> QueryCommandsAsync(CommandsQueryDto query, CancellationToken ct);

    /// <summary>Goes only to a daemon advertising <see cref="AgentLookupIpc.Capability"/>.</summary>
    Task<Files.FileSearchResult> QueryFilesAsync(FilesQueryDto query, CancellationToken ct);

    /// The agent's reply so far, the newest piece only, until the daemon or the agent's runtime ends.
    /// Ask only a daemon advertising <see cref="LiveReply.Capability"/>.
    IAsyncEnumerable<LiveReply> WatchReplyAsync(string agentId, CancellationToken ct);
}

/// One-shot Core IPC operations behind a fresh socket per call — no Hello negotiation (callers
/// already know daemon capabilities from LocalControlClient's Connected/AttachStatus), no
/// persistent connection. Mirrors the CLI's existing socket usage (AgentCommand.SendStopAsync,
/// DaemonConsentCommand's GetPolicyAsync/PutPolicyAsync) so the app shares the same wire
/// behavior without depending on CLI command code.
public sealed class LocalControlOps(DaemonStore store, string daemonName, TimeProvider time) : ILocalControlOps {
    // Internal seams for tests (same pattern as LocalControlClient):
    internal TimeSpan ConnectTimeout      = TimeSpan.FromSeconds(5);
    internal TimeSpan ReplyTimeout = TimeSpan.FromSeconds(10);
    internal TimeSpan StopReplyTimeout    = TimeSpan.FromSeconds(40); // StopAck lands only after graceful stop (~25s worst case)
    internal TimeSpan RenameReplyTimeout  = TimeSpan.FromSeconds(30); // the daemon makes a server round trip before it acks

    internal TimeSpan HandoffReplyTimeout = TimeSpan.FromSeconds(60); // the daemon fetches from origin before it answers

    const string DaemonUnreachable = "daemon_unreachable";
    const string DaemonRejected    = "daemon_rejected";
    const string UnexpectedReply   = "unexpected_reply";
    const string TimedOut          = "timed_out";

    public async Task<StopAgentResult> StopAgentAsync(string agentId, bool force, CancellationToken ct) {
        // An empty agentId is not "stop nothing" on the wire — the daemon's StopV2 handler
        // (AgentOrchestrator.LocalIpc.cs) reads it as stop-ALL. This is a Core API whose name
        // says "stop agent", so that footgun must never reach the socket.
        if (string.IsNullOrEmpty(agentId))
            throw new ArgumentException("agentId must not be empty — an empty id is interpreted by the daemon as stop-ALL", nameof(agentId));

        var reply = await ExchangeAsync(LocalFrame.StopV2(force, agentId), StopReplyTimeout, ct);
        return reply.Type switch {
            FrameType.StopAck => ParseStopAck(reply.Text, agentId),
            FrameType.Error   => new StopAgentResult(false, "error", reply.Text),
            _ => throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to stop ({reply.Type})"),
        };
    }

    public async Task<ConsentPolicyDto> GetConsentPolicyAsync(CancellationToken ct) {
        var reply = await ExchangeAsync(new LocalFrame(FrameType.ConsentRulesGet), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.ConsentRules:
                var dto = DeserializeOrThrow(reply.Text, ConsentIpcJsonContext.Default.ConsentPolicyDto, "malformed consent policy reply");
                if (!IsValidPolicy(dto)) throw new LocalControlOpsException(UnexpectedReply, "malformed consent policy reply");
                return dto!;
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to consent rules get ({reply.Type})");
        }
    }

    public async Task<ConsentAckDto> PutConsentPolicyAsync(ConsentPolicyDto policy, CancellationToken ct) {
        var json = JsonSerializer.Serialize(policy, ConsentIpcJsonContext.Default.ConsentPolicyDto);
        var reply = await ExchangeAsync(LocalFrame.ConsentJson(FrameType.ConsentRulesPut, json), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.ConsentAck:
                var ack = DeserializeOrThrow(reply.Text, ConsentIpcJsonContext.Default.ConsentAckDto, "malformed consent ack reply");
                if (ack is null) throw new LocalControlOpsException(UnexpectedReply, "malformed consent ack reply");
                return ack; // {} decodes to Ok=false, Error=null — returned as-is; presentation is the caller's job
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to consent rules put ({reply.Type})");
        }
    }

    public async Task<ConsentAckDto> PutConsentPolicyV2Async(ConsentPolicyPutV2Dto put, CancellationToken ct) {
        var json = JsonSerializer.Serialize(put, ConsentIpcJsonContext.Default.ConsentPolicyPutV2Dto);
        var reply = await ExchangeAsync(LocalFrame.ConsentJson(FrameType.ConsentRulesPutV2, json), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.ConsentAck:
                var ack = DeserializeOrThrow(reply.Text, ConsentIpcJsonContext.Default.ConsentAckDto, "malformed consent ack reply");
                if (ack is null) throw new LocalControlOpsException(UnexpectedReply, "malformed consent ack reply");
                return ack; // Ok=false (e.g. identity_mismatch) returned as-is — not an exception
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to consent rules put v2 ({reply.Type})");
        }
    }

    public async Task<ConsentAckDto> ResolveConsentAsync(ConsentResolveDto resolve, CancellationToken ct) {
        var json = JsonSerializer.Serialize(resolve, ConsentIpcJsonContext.Default.ConsentResolveDto);
        // ConsentResolveV2, never the v1 frame: a v1 daemon must fail closed at its codec rather
        // than resolve by id without the identity check.
        var reply = await ExchangeAsync(LocalFrame.ConsentJson(FrameType.ConsentResolveV2, json), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.ConsentAck:
                var ack = DeserializeOrThrow(reply.Text, ConsentIpcJsonContext.Default.ConsentAckDto, "malformed consent ack reply");
                if (ack is null) throw new LocalControlOpsException(UnexpectedReply, "malformed consent ack reply");
                return ack;
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to consent resolve ({reply.Type})");
        }
    }

    public async Task<PermissionAckDto> ResolvePermissionAsync(PermissionResolveDto resolve, CancellationToken ct) {
        var json  = JsonSerializer.Serialize(resolve, PermissionIpcJsonContext.Default.PermissionResolveDto);
        var reply = await ExchangeAsync(LocalFrame.PermissionJson(FrameType.PermissionResolve, json), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.PermissionAck:
                var ack = DeserializeOrThrow(reply.Text, PermissionIpcJsonContext.Default.PermissionAckDto, "malformed permission ack reply");
                if (ack is null) throw new LocalControlOpsException(UnexpectedReply, "malformed permission ack reply");
                return ack;
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to permission resolve ({reply.Type})");
        }
    }

    /// The ack lands only when the daemon's delivery settles, so this exchange has no reply
    /// timeout — the caller's own token is the only bound.
    public Task<SendTextResult> SendTextAsync(string agentId, string text, CancellationToken ct) =>
        ExchangeSendTextAsync(LocalFrame.InputJson(FrameType.SendText,
            JsonSerializer.Serialize(new SendTextDto(agentId, text), InputIpcJsonContext.Default.SendTextDto)), ct);

    public Task<SendTextResult> SendTextWithAttachmentsAsync(string agentId, string text, IReadOnlyList<string> attachmentIds, CancellationToken ct) =>
        ExchangeSendTextAsync(LocalFrame.InputJson(FrameType.SendTextWithAttachments,
            JsonSerializer.Serialize(new SendTextWithAttachmentsDto(agentId, text, [.. attachmentIds]), InputIpcJsonContext.Default.SendTextWithAttachmentsDto)), ct);

    public Task<SendTextResult> CompactAsync(string agentId, CancellationToken ct) => ExchangeSendTextAsync(LocalFrame.CompactAgent(agentId), ct);
    /// Answered once the daemon has typed what the lapsed agent's screen asks for, or found that nothing waits.
    public async Task<string> ConfirmSignInAsync(string agentId, CancellationToken ct) {
        var reply = await ExchangeAsync(LocalFrame.SignInConsent(agentId), ReplyTimeout, ct);
        return reply switch {
            { Type: FrameType.SignInConsentAck, Text: { } word } => word,
            _ => throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to sign-in consent ({reply.Type})"),
        };
    }

    async Task<SendTextResult> ExchangeSendTextAsync(LocalFrame request, CancellationToken ct) {
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(request, Timeout.InfiniteTimeSpan, ct);
        } catch (LocalControlOpsException ex) {
            return new SendTextResult(false, SendTextReasons.Transport, ex.Message, null);
        }
        switch (reply.Type) {
            case FrameType.SendTextAck:
                try {
                    var ack = DeserializeOrThrow(reply.Text, InputIpcJsonContext.Default.SendTextAckDto, "malformed send text ack reply");
                    if (ack is null) return new SendTextResult(false, SendTextReasons.Transport, "malformed send text ack reply", null);
                    return new SendTextResult(ack.Ok, ack.Reason, ack.Error, ack.Outcome);
                } catch (LocalControlOpsException ex) {
                    return new SendTextResult(false, SendTextReasons.Transport, ex.Message, null);
                }
            case FrameType.Error:
                return new SendTextResult(false, SendTextReasons.Transport, reply.Text, null);
            default:
                return new SendTextResult(false, SendTextReasons.Transport, $"unexpected daemon response to send text ({reply.Type})", null);
        }
    }

    /// <summary>Asks the daemon to restart: <paramref name="mode"/> is "when-idle", "now" or "force". The ack,
    /// "restarting" or "queued"; a refusal throws with reason daemon_rejected.</summary>
    public async Task<string> RequestRestartAsync(string mode, CancellationToken ct) {
        var reply = await ExchangeAsync(LocalFrame.Restart(mode), ReplyTimeout, ct);
        return reply.Type switch {
            FrameType.RestartAck => reply.Text,
            FrameType.Error      => throw new LocalControlOpsException(DaemonRejected, reply.Text),
            _ => throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to restart ({reply.Type})"),
        };
    }

    /// <summary>Asks the daemon to exit for good, keeping its agents for the next daemon to resume, once its interactive
    /// agents reach a turn boundary or its own turn wait runs out. <paramref name="waiting"/> is told that wait when the
    /// daemon holds the stop. Cancelling <paramref name="ct"/> closes the connection, which withdraws a stop still held.
    /// Returns once the daemon says it is stopping; a refusal or a broken exchange throws.</summary>
    public async Task StopAtTurnBoundaryAsync(Action<TimeSpan>? waiting, CancellationToken ct) {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try {
            using (var connectTimeoutCts = new CancellationTokenSource(ConnectTimeout, time))
            using (var connectLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token))
                await sock.ConnectAsync(new UnixDomainSocketEndPoint(store.SocketPath(daemonName)), connectLinkedCts.Token);

            await using var stream = new NetworkStream(sock, ownsSocket: false);
            var request = new ShutdownRequestDto("keep", "final", AtTurnBoundary: true);
            await FrameCodec.WriteAsync(stream, LocalFrame.Shutdown(request), ct);

            var reply = await ReadReplyAsync(stream, ReplyTimeout, ct);
            if (reply.Type == FrameType.ShutdownAck && ShutdownIpc.TryParseQueued(reply.Text, out var wait)) {
                waiting?.Invoke(wait);
                reply = await ReadReplyAsync(stream, wait + StopReplyTimeout, ct);
            }

            switch (reply.Type) {
                case FrameType.ShutdownAck when reply.Text == "stopping":
                    return;
                case FrameType.Error:
                    throw new LocalControlOpsException(DaemonRejected, reply.Text);
                default:
                    throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to shutdown ({reply.Type} {reply.Text})");
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (OperationCanceledException) {
            throw new LocalControlOpsException(TimedOut, "timed out waiting for the daemon");
        } catch (EndOfStreamException ex) {
            throw new LocalControlOpsException(UnexpectedReply, ex.Message);
        } catch (InvalidDataException ex) {
            throw new LocalControlOpsException(UnexpectedReply, ex.Message);
        } catch (Exception ex) when (ex is IOException or SocketException) {
            throw new LocalControlOpsException(DaemonUnreachable, ex.Message);
        }
    }

    async Task<LocalFrame> ReadReplyAsync(Stream stream, TimeSpan timeout, CancellationToken ct) {
        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        return await FrameCodec.ReadAsync(stream, linked.Token)
            ?? throw new LocalControlOpsException(UnexpectedReply, "daemon closed the connection without replying");
    }

    public async Task<DaemonSettingsAckDto> PutDaemonSettingsAsync(DaemonSettingsPutDto put, CancellationToken ct) {
        var json  = JsonSerializer.Serialize(put, SettingsIpcJsonContext.Default.DaemonSettingsPutDto);
        var reply = await ExchangeAsync(LocalFrame.SettingsJson(FrameType.DaemonSettingsPut, json), ReplyTimeout, ct);
        switch (reply.Type) {
            case FrameType.DaemonSettingsAck:
                var ack = DeserializeOrThrow(reply.Text, SettingsIpcJsonContext.Default.DaemonSettingsAckDto, "malformed daemon settings ack reply");
                if (ack is null) throw new LocalControlOpsException(UnexpectedReply, "malformed daemon settings ack reply");
                return ack; // Ok=false with a reason is returned as-is, never thrown
            case FrameType.Error:
                throw new LocalControlOpsException(DaemonRejected, reply.Text);
            default:
                throw new LocalControlOpsException(UnexpectedReply, $"unexpected daemon response to daemon settings put ({reply.Type})");
        }
    }

    public async Task<SessionRenameAckDto> RenameSessionAsync(SessionRenameDto rename, CancellationToken ct) {
        var json = JsonSerializer.Serialize(rename, RenameIpcJsonContext.Default.SessionRenameDto);
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(LocalFrame.RenameJson(FrameType.SessionRename, json), RenameReplyTimeout, ct);
        } catch (LocalControlOpsException) {
            return new SessionRenameAckDto(false, SessionRenameReasons.Transport, null);
        }
        if (reply.Type != FrameType.SessionRenameAck)
            return new SessionRenameAckDto(false, SessionRenameReasons.Transport, null);
        try {
            return JsonSerializer.Deserialize(reply.Text, RenameIpcJsonContext.Default.SessionRenameAckDto)
                ?? new SessionRenameAckDto(false, SessionRenameReasons.Transport, null);
        } catch (JsonException) {
            return new SessionRenameAckDto(false, SessionRenameReasons.Transport, null);
        }
    }

    public async Task<HandoffProbeReplyDto?> ProbeHandoffAsync(HandoffProbeRequestDto request, CancellationToken ct) {
        var json = JsonSerializer.Serialize(request, HandoffIpcJsonContext.Default.HandoffProbeRequestDto);
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(LocalFrame.HandoffJson(FrameType.HandoffProbe, json), HandoffReplyTimeout, ct);
        } catch (LocalControlOpsException) {
            return null;
        }
        if (reply.Type != FrameType.HandoffProbeReply) return null;
        try {
            return JsonSerializer.Deserialize(reply.Text, HandoffIpcJsonContext.Default.HandoffProbeReplyDto);
        } catch (JsonException) {
            return null;
        }
    }

    public async Task<HandoffOutcomeDto?> ReadHandoffOutcomeAsync(string sessionId, CancellationToken ct) {
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(LocalFrame.HandoffJson(FrameType.HandoffOutcomeQuery, sessionId), ReplyTimeout, ct);
        } catch (LocalControlOpsException) {
            return null;
        }
        if (reply.Type != FrameType.HandoffOutcomeReply) return null;
        try {
            return JsonSerializer.Deserialize(reply.Text, HandoffIpcJsonContext.Default.HandoffOutcomeReplyDto)?.Outcome;
        } catch (JsonException) {
            return null;
        }
    }

    public async Task<ResumeProbeReplyDto?> ProbeResumeAsync(ResumeProbeRequestDto request, CancellationToken ct) {
        var json = JsonSerializer.Serialize(request, ResumeInPlaceIpcJsonContext.Default.ResumeProbeRequestDto);
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(new LocalFrame(FrameType.ResumeProbe) { Text = json }, ReplyTimeout, ct);
        } catch (LocalControlOpsException) {
            return null;
        }
        if (reply.Type != FrameType.ResumeProbeReply) return null;
        try {
            return JsonSerializer.Deserialize(reply.Text, ResumeInPlaceIpcJsonContext.Default.ResumeProbeReplyDto);
        } catch (JsonException) {
            return null;
        }
    }

    public async Task<IReadOnlyList<HostedAgentCommand>> ListCommandsAsync(string agentId, CancellationToken ct) {
        LocalFrame reply;
        try {
            reply = await ExchangeAsync(LocalFrame.AgentCommands(agentId), ReplyTimeout, ct);
        } catch (LocalControlOpsException) {
            return [];
        }
        if (reply is not { Type: FrameType.AgentCommandsReply, Text.Length: > 0 }) return [];
        try {
            return JsonSerializer.Deserialize(reply.Text, AgentCommandsIpcJsonContext.Default.HostedAgentCommandArray) ?? [];
        } catch (JsonException) {
            return [];
        }
    }

    public async Task<CommandsQueryReplyDto> QueryCommandsAsync(CommandsQueryDto query, CancellationToken ct) {
        var json = JsonSerializer.Serialize(query, AgentLookupIpcJsonContext.Default.CommandsQueryDto);
        var reply = await LookupAsync(LocalFrame.CommandsQuery(json), FrameType.CommandsQueryReply, ct);
        try {
            return reply is null ? new([], AgentLookupIpc.DaemonUnreachable)
                : JsonSerializer.Deserialize(reply, AgentLookupIpcJsonContext.Default.CommandsQueryReplyDto) ?? new([], AgentLookupIpc.DaemonUnreachable);
        } catch (JsonException) {
            return new([], AgentLookupIpc.DaemonUnreachable);
        }
    }

    public async Task<Files.FileSearchResult> QueryFilesAsync(FilesQueryDto query, CancellationToken ct) {
        var json = JsonSerializer.Serialize(query, AgentLookupIpcJsonContext.Default.FilesQueryDto);
        var reply = await LookupAsync(LocalFrame.FilesQuery(json), FrameType.FilesQueryReply, ct);
        try {
            return reply is null ? new([], AgentLookupIpc.DaemonUnreachable)
                : JsonSerializer.Deserialize(reply, AgentLookupIpcJsonContext.Default.FileSearchResult) ?? new([], AgentLookupIpc.DaemonUnreachable);
        } catch (JsonException) {
            return new([], AgentLookupIpc.DaemonUnreachable);
        }
    }

    // A probe starts the coding tool, which can take most of HarnessCommandProbes' own 30 seconds.
    internal TimeSpan LookupReplyTimeout = TimeSpan.FromSeconds(40);

    async Task<string?> LookupAsync(LocalFrame request, FrameType replyType, CancellationToken ct) {
        try {
            var reply = await ExchangeAsync(request, LookupReplyTimeout, ct);
            return reply.Type == replyType ? reply.Text : null;
        } catch (LocalControlOpsException) {
            return null;
        }
    }

    public async IAsyncEnumerable<LiveReply> WatchReplyAsync(string agentId, [EnumeratorCancellation] CancellationToken ct) {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        NetworkStream? stream = null;
        try {
            try {
                using (var connectTimeoutCts = new CancellationTokenSource(ConnectTimeout, time))
                using (var connectLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token))
                    await sock.ConnectAsync(new UnixDomainSocketEndPoint(store.SocketPath(daemonName)), connectLinkedCts.Token);
                stream = new NetworkStream(sock, ownsSocket: false);
                await FrameCodec.WriteAsync(stream, LocalFrame.LiveReplyWatch(agentId), ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) {
                yield break;
            }

            while (true) {
                LiveReply reply;
                try {
                    if (await FrameCodec.ReadAsync(stream, ct) is not { Type: FrameType.LiveReply } frame) yield break;
                    reply = FrameCodec.ReadLiveReply(frame);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    throw;
                } catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException) {
                    yield break;
                }
                yield return reply;
            }
        } finally {
            if (stream is not null) await stream.DisposeAsync();
        }
    }

    static T? DeserializeOrThrow<T>(string json, JsonTypeInfo<T> typeInfo, string errorMessage) {
        try { return JsonSerializer.Deserialize(json, typeInfo); }
        catch (JsonException) { throw new LocalControlOpsException(UnexpectedReply, errorMessage); }
    }

    /// A StopAck reply must carry exactly one line for the requested agent id, with exactly two
    /// tab-separated fields and a status in the StopAck vocabulary — anything else (missing,
    /// duplicated, malformed, or an unknown status token) is a protocol violation, not a result.
    static StopAgentResult ParseStopAck(string text, string agentId) {
        var lines = text.Length == 0 ? [] : text.Split('\n');
        string? status = null;
        var matches = 0;
        foreach (var line in lines) {
            var parts = line.Split('\t');
            if (parts.Length == 0 || parts[0] != agentId) continue;
            matches++;
            if (parts.Length == 2) status = parts[1];
        }
        if (matches != 1 || status is not ("stopped" or "failed" or "skipped" or "missing"))
            throw new LocalControlOpsException(UnexpectedReply, $"malformed StopAck reply for {agentId}");
        return status == "missing"
            ? new StopAgentResult(false, "error", $"no such agent {agentId}")
            : new StopAgentResult(status == "stopped", status, null);
    }

    /// STJ source-gen does not enforce non-nullable members on deserialize — the daemon's own
    /// receive path guards for exactly this (LaunchConsentIpc.HandleRulesPutAsync); this mirrors
    /// it on the read side so a caller can dereference every field of a returned policy.
    static bool IsValidPolicy(ConsentPolicyDto? dto) {
        if (dto?.Default is not ("allow" or "deny" or "prompt")) return false;
        if (dto.PromptTimeoutSeconds < 1) return false;
        if (dto.Rules is null) return false;
        foreach (var r in dto.Rules) {
            if (r is null) return false;
            if (r.Action is not ("allow" or "deny")) return false;
        }
        return true;
    }

    /// One fresh socket: connect → write the request → read the single reply → close. Phase
    /// timeouts are linked CancellationTokenSources (the LocalControlClient pattern), never
    /// WaitAsync (which would abandon the socket op rather than cancel it). Catch precedence is
    /// pinned: caller-token cancellation propagates as-is and is checked FIRST, so it
    /// can never be misreported as a timeout; EndOfStreamException is checked before the general
    /// IOException branch because it derives from IOException.
    async Task<LocalFrame> ExchangeAsync(LocalFrame request, TimeSpan replyTimeout, CancellationToken ct) {
        using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try {
            using (var connectTimeoutCts = new CancellationTokenSource(ConnectTimeout, time))
            using (var connectLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connectTimeoutCts.Token))
                await sock.ConnectAsync(new UnixDomainSocketEndPoint(store.SocketPath(daemonName)), connectLinkedCts.Token);

            await using var stream = new NetworkStream(sock, ownsSocket: false);
            await FrameCodec.WriteAsync(stream, request, ct);

            using var replyTimeoutCts = new CancellationTokenSource(replyTimeout, time);
            using var replyLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, replyTimeoutCts.Token);
            var reply = await FrameCodec.ReadAsync(stream, replyLinkedCts.Token);
            if (reply is null) throw new LocalControlOpsException(UnexpectedReply, "daemon closed the connection without replying");
            return reply;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (OperationCanceledException) {
            throw new LocalControlOpsException(TimedOut, "timed out waiting for the daemon");
        } catch (EndOfStreamException ex) {
            throw new LocalControlOpsException(UnexpectedReply, ex.Message);
        } catch (InvalidDataException ex) { // undecodable frame (bad length prefix, unknown type byte)
            throw new LocalControlOpsException(UnexpectedReply, ex.Message);
        } catch (Exception ex) when (ex is IOException or SocketException) {
            throw new LocalControlOpsException(DaemonUnreachable, ex.Message);
        }
    }
}
