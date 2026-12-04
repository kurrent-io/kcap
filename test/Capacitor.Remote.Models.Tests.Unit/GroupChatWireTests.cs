using System.Text.Json;

namespace Capacitor.Remote.Models.Tests.Unit;

public class GroupChatWireTests {
    static readonly Guid Request = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid Message = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid Turn    = Guid.Parse("33333333-3333-3333-3333-333333333333");

    static readonly string[] AllLiterals = [
        GroupChatWireLiterals.Detail, GroupChatWireLiterals.EntryPage, GroupChatWireLiterals.Membership,
        GroupChatWireLiterals.RefusalError,
    ];

    [Test]
    public async Task A_participants_introduction_reads_when_present_and_null_when_absent() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.Detail, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;

        await Assert.That(dto.Participants[1].IntroducedSessionId).IsEqualTo("s-guest");
        await Assert.That(dto.Participants[1].IntroducedThrough).IsEqualTo(6L);
        await Assert.That(dto.Participants[0].IntroducedSessionId).IsNull();
        await Assert.That(dto.Participants[0].IntroducedThrough).IsNull();
    }

    [Test]
    public async Task The_create_request_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.CreateRequest, RemoteModelsJsonContext.Default.CreateGroupChatRequestDto)!;
        await Assert.That(dto.RequestId).IsEqualTo(Request);
        await Assert.That(dto.HostAgentId).IsEqualTo("agent-1");
        await Assert.That(dto.Vendor).IsEqualTo("claude");
        await Assert.That(dto.Model).IsEqualTo("opus");
        await Assert.That(dto.Effort).IsEqualTo("high");
        await Assert.That(dto.AccountId).IsEqualTo("acct-1");
    }

    [Test]
    public async Task The_invite_request_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.InviteRequest, RemoteModelsJsonContext.Default.InviteGroupChatParticipantRequestDto)!;
        await Assert.That(dto.RequestId).IsEqualTo(Request);
        await Assert.That(dto.Vendor).IsEqualTo("codex");
        await Assert.That(dto.Model).IsEqualTo("gpt-5");
        await Assert.That(dto.Effort).IsEqualTo("low");
        await Assert.That(dto.AccountId).IsEqualTo("acct-2");
    }

    [Test]
    public async Task The_post_message_request_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.PostMessageRequest, RemoteModelsJsonContext.Default.PostGroupChatMessageRequestDto)!;
        await Assert.That(dto.MessageId).IsEqualTo(Message);
        await Assert.That(dto.Text).IsEqualTo("hello");
        await Assert.That(dto.AttachmentIds!).IsEquivalentTo(new[] { "a1", "a2" });
    }

    [Test]
    public async Task The_make_main_request_reads_its_participant() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.MakeMainRequest, RemoteModelsJsonContext.Default.MakeGroupChatMainRequestDto)!;
        await Assert.That(dto.ParticipantId).IsEqualTo("p1");
    }

    [Test]
    public async Task The_write_response_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.WriteResponse, RemoteModelsJsonContext.Default.GroupChatWriteResponseDto)!;
        await Assert.That(dto.GroupId).IsEqualTo("g1");
        await Assert.That(dto.ParticipantId).IsEqualTo("p1");
        await Assert.That(dto.MessageId).IsEqualTo(Message);
        await Assert.That(dto.TurnId).IsEqualTo(Turn);
        await Assert.That(dto.Steered).IsTrue();
    }

    [Test]
    public async Task The_refusal_reads_its_code_and_reason() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.RefusalError, RemoteModelsJsonContext.Default.GroupChatRefusalDto)!;
        await Assert.That(dto.Code).IsEqualTo("group_closed");
        await Assert.That(dto.Reason).IsEqualTo("The group is closed.");
    }

    [Test]
    public async Task The_detail_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.Detail, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;
        await Assert.That(dto.GroupId).IsEqualTo("g1");
        await Assert.That(dto.HostSessionId).IsEqualTo("s-host");
        await Assert.That(dto.HostCutoffEventNumber).IsEqualTo(41L);
        await Assert.That(dto.State).IsEqualTo("open");
        await Assert.That(dto.MainParticipantId).IsEqualTo("p1");
        await Assert.That(dto.DaemonName).IsEqualTo("box");
        await Assert.That(dto.CreatedAt).IsEqualTo(DateTimeOffset.Parse("2026-01-02T03:04:05+00:00"));
        await Assert.That(dto.ClosedAt).IsNull();

        await Assert.That(dto.Participants.Count).IsEqualTo(2);
        var host = dto.Participants[0];
        await Assert.That(host.ParticipantId).IsEqualTo("p1");
        await Assert.That(host.Vendor).IsEqualTo("claude");
        await Assert.That(host.Model).IsEqualTo("opus");
        await Assert.That(host.IsHost).IsTrue();
        await Assert.That(host.IsMain).IsTrue();
        await Assert.That(host.State).IsEqualTo("live");
        await Assert.That(host.AgentId).IsEqualTo("agent-1");
        await Assert.That(host.SessionId).IsEqualTo("s-host");
        await Assert.That(host.EarlierSessionIds).IsEquivalentTo(new[] { "s-old" });
        var invited = dto.Participants[1];
        await Assert.That(invited.State).IsEqualTo("invited");
        await Assert.That(invited.IsHost).IsFalse();
        await Assert.That(invited.AgentId).IsNull();
        await Assert.That(invited.SessionId).IsNull();
        await Assert.That(invited.EarlierSessionIds).IsEmpty();

        await Assert.That(dto.Turns.Count).IsEqualTo(6);
        var unclear = dto.Turns[3];
        await Assert.That(unclear.TurnId).IsEqualTo(Guid.Parse("00000000-0000-0000-0000-000000000004"));
        await Assert.That(unclear.ParticipantId).IsEqualTo("p2");
        await Assert.That(unclear.Kind).IsEqualTo("message");
        await Assert.That(unclear.MessageId).IsEqualTo(Guid.Parse("00000000-0000-0000-0000-0000000000a4"));
        await Assert.That(unclear.State).IsEqualTo("unclear");
        await Assert.That(unclear.Reason).IsEqualTo("inactivity");
        await Assert.That(unclear.RequestedAt).IsEqualTo(DateTimeOffset.Parse("2026-01-02T03:04:05+00:00"));
        await Assert.That(dto.Turns[0].Reason).IsNull();
        await Assert.That(dto.Turns[1].BlockedOn).IsEqualTo(GroupChatTurnBlockers.Permission);
        await Assert.That(dto.Turns[0].BlockedOn).IsNull();
    }

    [Test]
    public async Task A_participants_display_reads_when_present_and_null_when_absent() {
        var literal = GroupChatWireLiterals.Detail.Replace("\"participant_id\":\"p2\",", "\"participant_id\":\"p2\",\"display\":\"Codex 2\",", StringComparison.Ordinal);
        var dto = JsonSerializer.Deserialize(literal, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;

        await Assert.That(dto.Participants[1].Display).IsEqualTo("Codex 2");
        await Assert.That(dto.Participants[0].Display).IsNull();
    }

    [Test]
    [Arguments(GroupChatTurnWaitReasons.AgentBusy)]
    [Arguments(GroupChatTurnWaitReasons.QuestionOpen)]
    [Arguments(GroupChatTurnWaitReasons.DaemonOffline)]
    [Arguments(GroupChatTurnWaitReasons.Queued)]
    public async Task A_waiting_turn_reads_the_reason_it_waits_on(string reason) {
        var literal = GroupChatWireLiterals.Detail.Replace("\"state\":\"waiting\",\"reason\":null", $"\"state\":\"waiting\",\"reason\":\"{reason}\"", StringComparison.Ordinal);
        var dto = JsonSerializer.Deserialize(literal, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;

        await Assert.That(dto.Turns[0].Reason).IsEqualTo(reason);
    }

    [Test]
    public async Task A_turn_from_a_server_without_blocked_on_reads_as_not_blocked() {
        var literal = GroupChatWireLiterals.Detail.Replace(",\"blocked_on\":\"permission\"", "", StringComparison.Ordinal);
        var dto = JsonSerializer.Deserialize(literal, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;

        await Assert.That(dto.Turns[1].BlockedOn).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_detail_without_its_host_session_reads(bool explicitNulls) {
        var json = explicitNulls
            ? GroupChatWireLiterals.DetailWithoutHost
            : GroupChatWireLiterals.DetailWithoutHost.Replace("\"host_session_id\":null,\"host_cutoff_event_number\":null,", "");

        var dto = JsonSerializer.Deserialize(json, RemoteModelsJsonContext.Default.GroupChatDetailDto)!;

        await Assert.That(dto.HostSessionId).IsNull();
        await Assert.That(dto.HostCutoffEventNumber).IsNull();
        await Assert.That(dto.MainParticipantId).IsEqualTo("p2");
    }

    [Test]
    public async Task The_entry_page_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.EntryPage, RemoteModelsJsonContext.Default.GroupChatEntryPageDto)!;
        await Assert.That(dto.NextCursor).IsEqualTo("124");
        var entry = dto.Entries.Single();
        await Assert.That(entry.Cursor).IsEqualTo("123");
        await Assert.That(entry.Kind).IsEqualTo("message");
        await Assert.That(entry.At).IsEqualTo(DateTimeOffset.Parse("2026-01-02T03:04:05+00:00"));
        await Assert.That(entry.Author!.Kind).IsEqualTo("agent");
        await Assert.That(entry.Author.Id).IsEqualTo("p1");
        await Assert.That(entry.Author.Display).IsEqualTo("Claude");
        await Assert.That(entry.Author.Vendor).IsEqualTo("claude");
        await Assert.That(entry.MessageId).IsEqualTo(Guid.Parse("00000000-0000-0000-0000-0000000000a1"));
        await Assert.That(entry.Text).IsEqualTo("hi");
        await Assert.That(entry.ParticipantId).IsEqualTo("p1");
        await Assert.That(entry.TurnId).IsEqualTo(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        await Assert.That(entry.SourceSessionId).IsEqualTo("s-host");
    }

    [Test]
    public async Task The_membership_reads_every_member() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.Membership, RemoteModelsJsonContext.Default.GroupChatMembershipDto)!;
        await Assert.That(dto.GroupId).IsEqualTo("g1");
        await Assert.That(dto.Role).IsEqualTo("host");
        await Assert.That(dto.IsMain).IsTrue();
        await Assert.That(dto.ParticipantVendors).IsEquivalentTo(new[] { "claude", "codex" });
        await Assert.That(dto.Left).IsFalse();
    }

    /// A membership whose participant left reads as left; one from a server that does not send the field reads as not.
    [Test]
    [Arguments(GroupChatWireLiterals.MembershipBeforeLeft, false)]
    [Arguments("""{"group_id":"g1","role":"host","is_main":false,"participant_vendors":["claude"],"left":true}""", true)]
    public async Task The_membership_reads_left_and_defaults_it_to_false(string json, bool left) {
        var dto = JsonSerializer.Deserialize(json, RemoteModelsJsonContext.Default.GroupChatMembershipDto)!;
        await Assert.That(dto.Left).IsEqualTo(left);
    }

    [Test]
    public async Task The_hub_records_carry_their_group() {
        var subscribe   = JsonSerializer.Deserialize(GroupChatWireLiterals.SubscribeRequest, RemoteModelsJsonContext.Default.GroupChatSubscribeRequestDto)!;
        var unsubscribe = JsonSerializer.Deserialize(GroupChatWireLiterals.UnsubscribeRequest, RemoteModelsJsonContext.Default.GroupChatUnsubscribeRequestDto)!;
        var changed     = JsonSerializer.Deserialize(GroupChatWireLiterals.ChangedArgs, RemoteModelsJsonContext.Default.GroupChatChangedArgsDto)!;
        await Assert.That(subscribe.GroupId).IsEqualTo("g1");
        await Assert.That(unsubscribe.GroupId).IsEqualTo("g1");
        await Assert.That(changed.GroupId).IsEqualTo("g1");
        await Assert.That(JsonSerializer.Serialize(subscribe, RemoteModelsJsonContext.Default.GroupChatSubscribeRequestDto)).IsEqualTo(GroupChatWireLiterals.SubscribeRequest);
    }

    [Test]
    public async Task A_request_serializes_to_the_server_literal() {
        var dto = new CreateGroupChatRequestDto {
            RequestId = Request, HostAgentId = "agent-1", Vendor = "claude", Model = "opus", Effort = "high", AccountId = "acct-1",
        };
        await Assert.That(JsonSerializer.Serialize(dto, RemoteModelsJsonContext.Default.CreateGroupChatRequestDto)).IsEqualTo(GroupChatWireLiterals.CreateRequest);
    }

    [Test]
    public async Task Tokens_match_the_server_literals() {
        var seen = new List<(string Group, string Value)>();
        foreach (var literal in AllLiterals) {
            using var doc = JsonDocument.Parse(literal);
            Collect(doc.RootElement, seen);
        }

        var states   = Constants(typeof(GroupChatStates));
        var kinds    = Constants(typeof(GroupChatEntryKinds));
        var roles    = Constants(typeof(GroupChatRoles));
        var codes    = Constants(typeof(GroupChatRefusalCodes));
        var failures = Constants(typeof(GroupChatTurnFailureCodes));
        var unclear  = Constants(typeof(GroupChatUnclearReasons));

        foreach (var (group, value) in seen) {
            var known = group switch {
                "state"  => states,
                "kind"   => kinds,
                "role"   => roles,
                "code"   => codes,
                "failed" => failures,
                "unclear" => unclear,
                _ => null,
            };
            if (known is not null) await Assert.That(known).Contains(value);
        }
        await Assert.That(seen.Count).IsGreaterThan(10);
    }

    static void Collect(JsonElement element, List<(string, string)> seen, string? state = null) {
        switch (element.ValueKind) {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) Collect(item, seen);
                break;
            case JsonValueKind.Object:
                var turnState = element.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                foreach (var property in element.EnumerateObject()) {
                    if (property.Value.ValueKind == JsonValueKind.String) {
                        var value = property.Value.GetString()!;
                        switch (property.Name) {
                            case "state" or "kind" or "role" or "code":
                                if (property.Name == "kind" && element.TryGetProperty("display", out _)) break;
                                seen.Add((property.Name, value));
                                break;
                            case "reason" when turnState == "unclear":
                                seen.Add(("unclear", value));
                                break;
                            case "reason" when turnState == "failed":
                                seen.Add(("failed", value));
                                break;
                        }
                    } else Collect(property.Value, seen);
                }
                break;
        }
    }

    static string[] Constants(Type type) =>
        type.GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToArray();

    [Test]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Open), "open")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Closed), "closed")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Invited), "invited")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Launching), "launching")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Live), "live")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Stopped), "stopped")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Left), "left")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Waiting), "waiting")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Running), "running")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Held), "held")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Unclear), "unclear")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Failed), "failed")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Settled), "settled")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Cancelled), "cancelled")]
    [Arguments(typeof(GroupChatStates), nameof(GroupChatStates.Refused), "refused")]
    [Arguments(typeof(GroupChatEntryKinds), nameof(GroupChatEntryKinds.Message), "message")]
    [Arguments(typeof(GroupChatEntryKinds), nameof(GroupChatEntryKinds.MainChanged), "main_changed")]
    [Arguments(typeof(GroupChatEntryKinds), nameof(GroupChatEntryKinds.ParticipantJoined), "participant_joined")]
    [Arguments(typeof(GroupChatEntryKinds), nameof(GroupChatEntryKinds.ParticipantLeft), "participant_left")]
    [Arguments(typeof(GroupChatEntryKinds), nameof(GroupChatEntryKinds.TurnFailed), "turn_failed")]
    [Arguments(typeof(GroupChatTurnKinds), nameof(GroupChatTurnKinds.Main), "main")]
    [Arguments(typeof(GroupChatTurnKinds), nameof(GroupChatTurnKinds.Handoff), "handoff")]
    [Arguments(typeof(GroupChatTurnKinds), nameof(GroupChatTurnKinds.Introduce), "introduce")]
    [Arguments(typeof(GroupChatRoles), nameof(GroupChatRoles.Host), "host")]
    [Arguments(typeof(GroupChatRoles), nameof(GroupChatRoles.Participant), "participant")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.InvalidRequest), "invalid_request")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.AgentNotEligible), "agent_not_eligible")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.AlreadyGrouped), "already_grouped")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.HostNotResumable), "host_not_resumable")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.HostNotOwned), "host_not_owned")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.SharedWorkspaceUnsupported), "shared_workspace_unsupported")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.VendorNotAdvertised), "vendor_not_advertised")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.DaemonOffline), "daemon_offline")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.GroupClosed), "group_closed")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.ParticipantUnknown), "participant_unknown")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.AlreadyMain), "already_main")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.MessageIdConflict), "message_id_conflict")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.TurnNotCancellable), "turn_not_cancellable")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.HostCannotLeave), "host_cannot_leave")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.LaunchFailed), "launch_failed")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.NotDelivered), "not_delivered")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.AgentStopped), "agent_stopped")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.SessionMoved), "session_moved")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.GroupClosed), "group_closed")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.TurnFailed), "turn_failed")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.MessageTooLargeForTransport), "message_too_large_for_transport")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.SliceUnavailable), "slice_unavailable")]
    [Arguments(typeof(GroupChatTurnFailureCodes), nameof(GroupChatTurnFailureCodes.HostNotResumable), "host_not_resumable")]
    [Arguments(typeof(GroupChatUnclearReasons), nameof(GroupChatUnclearReasons.Inactivity), "inactivity")]
    [Arguments(typeof(GroupChatUnclearReasons), nameof(GroupChatUnclearReasons.Ceiling), "ceiling")]
    [Arguments(typeof(GroupChatUnclearReasons), nameof(GroupChatUnclearReasons.ForeignTurn), "foreign_turn")]
    [Arguments(typeof(GroupChatLaunchFeatures), nameof(GroupChatLaunchFeatures.GroupChat), "group-chat/1")]
    [Arguments(typeof(WireTokens), nameof(WireTokens.GroupChatNotFound), "Group chat not found.")]
    [Arguments(typeof(WireTokens), nameof(WireTokens.InjectedHistoryKey), "$injectedHistory")]
    public async Task A_token_pins_its_server_literal(Type owner, string name, string literal) {
        var field = owner.GetField(name)!;
        await Assert.That((string)field.GetRawConstantValue()!).IsEqualTo(literal);
    }

    [Test]
    public async Task A_daemon_listing_carries_its_capabilities() {
        var info = JsonSerializer.Deserialize(GroupChatWireLiterals.ListedDaemonWithCapabilities, RemoteModelsJsonContext.Default.DaemonInfo)!;
        await Assert.That(info.Capabilities!).IsEquivalentTo(new[] { "shared-workspace/1" });
        await Assert.That(info.HostedVendorCapabilities!["claude"]).IsEquivalentTo(new[] { "resume/1" });
    }

    [Test]
    public async Task A_daemon_listing_from_an_older_server_has_no_capabilities() {
        var info = JsonSerializer.Deserialize(GroupChatWireLiterals.ListedDaemonBeforeCapabilities, RemoteModelsJsonContext.Default.DaemonInfo)!;
        await Assert.That(info.Capabilities).IsNull();
        await Assert.That(info.HostedVendorCapabilities).IsNull();
    }

    [Test]
    public async Task A_listing_row_carries_its_group() {
        const string json = """{"session_id":"s1","status":"active","access_level":"full","started_at":"2026-01-02T03:04:05+00:00","last_activity_at":"2026-01-02T03:04:05+00:00","group_chat":{"group_id":"g1","role":"host","is_main":true,"participant_vendors":["claude"]}}""";
        var row = JsonSerializer.Deserialize(json, RemoteModelsJsonContext.Default.RepoSessionDto)!;
        await Assert.That(row.GroupChat!.GroupId).IsEqualTo("g1");
    }

    [Test]
    public async Task A_listing_row_from_an_older_server_has_no_group() {
        const string json = """{"session_id":"s1","status":"active","access_level":"full","started_at":"2026-01-02T03:04:05+00:00","last_activity_at":"2026-01-02T03:04:05+00:00"}""";
        var row = JsonSerializer.Deserialize(json, RemoteModelsJsonContext.Default.RepoSessionDto)!;
        await Assert.That(row.GroupChat).IsNull();
    }

    [Test]
    public async Task Routes_escape_their_segments() {
        var turn = Guid.Parse("33333333-3333-3333-3333-333333333333");
        await Assert.That(ApiRoutes.GroupChats).IsEqualTo("api/group-chats");
        await Assert.That(ApiRoutes.GroupChat("a b")).IsEqualTo("api/group-chats/a%20b");
        await Assert.That(ApiRoutes.GroupChatParticipants("a b")).IsEqualTo("api/group-chats/a%20b/participants");
        await Assert.That(ApiRoutes.GroupChatParticipant("a b", "p/1")).IsEqualTo("api/group-chats/a%20b/participants/p%2F1");
        await Assert.That(ApiRoutes.GroupChatMain("a b")).IsEqualTo("api/group-chats/a%20b/main");
        await Assert.That(ApiRoutes.GroupChatMessages("a b")).IsEqualTo("api/group-chats/a%20b/messages");
        await Assert.That(ApiRoutes.GroupChatTurnCancel("a b", turn)).IsEqualTo($"api/group-chats/a%20b/turns/{turn}/cancel");
        await Assert.That(ApiRoutes.GroupChatClose("a b")).IsEqualTo("api/group-chats/a%20b/close");
        await Assert.That(ApiRoutes.GroupChatEntries("a b", "12", 50)).IsEqualTo("api/group-chats/a%20b/entries?after=12&limit=50");
        await Assert.That(ApiRoutes.GroupChatEntries("a b", null, 50)).IsEqualTo("api/group-chats/a%20b/entries?limit=50");
    }

    [Test]
    public async Task The_hub_names_match_the_server() {
        await Assert.That(HubMethods.SubscribeToGroupChat).IsEqualTo("SubscribeToGroupChat");
        await Assert.That(HubMethods.UnsubscribeFromGroupChat).IsEqualTo("UnsubscribeFromGroupChat");
        await Assert.That(HubBroadcasts.GroupChatChanged).IsEqualTo("GroupChatChanged");
    }
}
