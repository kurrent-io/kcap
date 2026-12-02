using System.Text.Json;

namespace Capacitor.Remote.Models.Tests.Unit;

/// <summary>Pins the desktop mirror of the guest-ask wire to the server's literals.</summary>
public class GroupChatGuestWireTests {
    const string AskRequest =
        """{"message_id":"22222222-2222-2222-2222-222222222222","text":"why?","attachment_ids":null,"recipient_participant_id":"p2","pointed_message_id":"44444444-4444-4444-4444-444444444444"}""";

    const string AnswerEntryPage =
        """{"entries":[{"cursor":"125","kind":"message","at":"2026-01-02T03:04:05+00:00","author":{"kind":"agent","id":"p2","display":"Codex","vendor":"codex"},"message_id":"00000000-0000-0000-0000-0000000000a2","text":"because","participant_id":"p2","turn_id":"33333333-3333-3333-3333-333333333333","source_session_id":"s-guest","recipient_participant_id":"p2","answers_turn_id":"33333333-3333-3333-3333-333333333333"}],"next_cursor":"126"}""";

    static readonly Guid Message = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid Pointed = Guid.Parse("44444444-4444-4444-4444-444444444444");
    static readonly Guid Turn    = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Test]
    public async Task An_ask_request_reads_its_recipient_and_pointed_message() {
        var dto = JsonSerializer.Deserialize(AskRequest, RemoteModelsJsonContext.Default.PostGroupChatMessageRequestDto)!;
        await Assert.That(dto.MessageId).IsEqualTo(Message);
        await Assert.That(dto.Text).IsEqualTo("why?");
        await Assert.That(dto.RecipientParticipantId).IsEqualTo("p2");
        await Assert.That(dto.PointedMessageId).IsEqualTo(Pointed);
        await Assert.That(JsonSerializer.Serialize(dto, RemoteModelsJsonContext.Default.PostGroupChatMessageRequestDto)).IsEqualTo(AskRequest);
    }

    [Test]
    public async Task A_main_post_reads_and_writes_no_guest_fields() {
        var dto = JsonSerializer.Deserialize(GroupChatWireLiterals.PostMessageRequest, RemoteModelsJsonContext.Default.PostGroupChatMessageRequestDto)!;
        await Assert.That(dto.RecipientParticipantId).IsNull();
        await Assert.That(dto.PointedMessageId).IsNull();
        await Assert.That(JsonSerializer.Serialize(dto, RemoteModelsJsonContext.Default.PostGroupChatMessageRequestDto))
            .IsEqualTo(GroupChatWireLiterals.PostMessageRequest);
    }

    [Test]
    public async Task An_answer_entry_reads_its_recipient_and_answered_turn() {
        var page  = JsonSerializer.Deserialize(AnswerEntryPage, RemoteModelsJsonContext.Default.GroupChatEntryPageDto)!;
        var entry = page.Entries[0];
        await Assert.That(entry.RecipientParticipantId).IsEqualTo("p2");
        await Assert.That(entry.AnswersTurnId).IsEqualTo(Turn);
    }

    /// <summary>A failed turn's entry carries its code beside the sentence older desktops show as its text.</summary>
    [Test]
    public async Task A_turn_failed_entry_reads_its_code_and_sentence() {
        const string literal =
            """{"entries":[{"cursor":"130","kind":"turn_failed","at":"2026-01-02T03:04:05+00:00","author":null,"message_id":null,"text":"the agent stopped before it answered","participant_id":null,"turn_id":"33333333-3333-3333-3333-333333333333","source_session_id":null,"code":"agent_stopped"}],"next_cursor":null}""";
        var entry = JsonSerializer.Deserialize(literal, RemoteModelsJsonContext.Default.GroupChatEntryPageDto)!.Entries[0];

        await Assert.That(entry.Code).IsEqualTo(GroupChatTurnFailureCodes.AgentStopped);
        await Assert.That(entry.Text).IsEqualTo("the agent stopped before it answered");
    }

    [Test]
    public async Task An_entry_without_guest_members_reads_both_as_null() {
        var page  = JsonSerializer.Deserialize(GroupChatWireLiterals.EntryPage, RemoteModelsJsonContext.Default.GroupChatEntryPageDto)!;
        var entry = page.Entries[0];
        await Assert.That(entry.RecipientParticipantId).IsNull();
        await Assert.That(entry.AnswersTurnId).IsNull();
    }

    [Test]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.RecipientIsMain), "recipient_is_main")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.PointedMessageUnknown), "pointed_message_unknown")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.TurnNotRetryable), "turn_not_retryable")]
    [Arguments(typeof(GroupChatRefusalCodes), nameof(GroupChatRefusalCodes.AsksUnavailable), "asks_unavailable")]
    [Arguments(typeof(GroupChatTurnKinds), nameof(GroupChatTurnKinds.Ask), "ask")]
    public async Task A_token_pins_its_server_literal(Type owner, string name, string literal) {
        var field = owner.GetField(name)!;
        await Assert.That((string)field.GetRawConstantValue()!).IsEqualTo(literal);
    }

    [Test]
    public async Task The_turn_routes_escape_their_segments() {
        await Assert.That(ApiRoutes.GroupChatTurnAcceptOutput("a b", Turn)).IsEqualTo($"api/group-chats/a%20b/turns/{Turn}/accept-output");
        await Assert.That(ApiRoutes.GroupChatTurnRetry("a b", Turn)).IsEqualTo($"api/group-chats/a%20b/turns/{Turn}/retry");
    }
}
