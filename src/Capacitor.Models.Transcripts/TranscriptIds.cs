using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;

namespace Capacitor.Models.Transcripts;

/// Every id a projection derives. The server's dedup set is keyed by these, so the bytes hashed
/// here are a persistence contract: a Guid contributes its own 16-byte layout, a string its UTF-8.
public static class TranscriptIds {
    public static Guid Hash(ReadOnlySpan<byte> bytes) => new(XxHash128.Hash(bytes));

    public static Guid Sibling(Guid primary, string suffix) {
        var suffixBytes = Encoding.UTF8.GetBytes(suffix);
        var input       = new byte[16 + suffixBytes.Length];
        primary.TryWriteBytes(input);
        suffixBytes.CopyTo(input, 16);
        return Hash(input);
    }

    /// One per response, whatever line reports its usage: the id of the response's first event names it.
    public static Guid UsageAttribution(Guid anchorEventId) => Sibling(anchorEventId, "usage-applied");

    /// One per result a record corrects, under the record's own id.
    public static Guid ResultAmendment(Guid recordId, string callId) => Sibling(recordId, "amend:" + callId);

    public static Guid ClaudeFallback(int lineNumber, string line) => NumberedLine(lineNumber, line);

    public static Guid ClaudeBlock(Guid recordId, int blockIndex) =>
        Sibling(recordId, string.Create(CultureInfo.InvariantCulture, $"block:{blockIndex}"));

    /// The server's own derivation: the session's canonical id (a GUID as 32 lowercase hex digits, any other id as
    /// given), then the record id, then the image's index little-endian. A subagent's stream hashes its session's id.
    public static Guid ClaudeAttachment(string sessionId, Guid recordId, int blockIndex) {
        var scopeBytes = Encoding.UTF8.GetBytes(Guid.TryParse(sessionId, out var session) ? session.ToString("N") : sessionId);
        var input      = new byte[scopeBytes.Length + 20];
        scopeBytes.CopyTo(input, 0);
        recordId.TryWriteBytes(input.AsSpan(scopeBytes.Length));
        BinaryPrimitives.WriteInt32LittleEndian(input.AsSpan(scopeBytes.Length + 16), blockIndex);
        return Hash(input);
    }

    /// One per cancelled prompt, whichever prompt replaced it: an `r` byte, then the prompt's id.
    public static Guid ClaudeRetraction(Guid cancelledPromptId) {
        var input = new byte[17];
        input[0] = (byte)'r';
        cancelledPromptId.TryWriteBytes(input.AsSpan(1));
        return Hash(input);
    }

    /// A result the rollout records only as the completion of a call, under the completion's own id.
    public static Guid CodexCompletion(Guid recordId) => Sibling(recordId, "completion");

    /// One half of an item the Codex app server reports: <c>codex-item:{threadId}:{turnId}:{itemId}:{kind}</c>. Threads
    /// share a connection and can reuse each other's item ids.
    public static Guid CodexItem(string threadId, string turnId, string itemId, string kind) =>
        Hash(Encoding.UTF8.GetBytes($"codex-item:{threadId}:{turnId}:{itemId}:{kind}"));

    public static Guid CodexRecord(string line) => Hash(Encoding.UTF8.GetBytes(line));

    /// An Antigravity step carries only a per-conversation index, so its id is the hash of its line. Each part
    /// a planner step emits is a <see cref="Sibling"/> of it, and so is the id it gives each tool call.
    public static Guid AntigravityStep(string line) => Hash(Encoding.UTF8.GetBytes(line));

    /// One part of a step the Antigravity engine reports, by the step's place in its trajectory. The engine sends the whole
    /// trajectory again when a conversation is reopened.
    public static Guid AntigravityEngineStep(string trajectoryId, long stepIndex, string part) =>
        Hash(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"antigravity-step:{trajectoryId}:{stepIndex}:{part}")));

    /// One per generation row in a stream, whatever line restates it: the recorder re-sends a row with its
    /// tokens corrected or its model renamed, and the row's usage must count once.
    public static Guid AntigravityUsage(string idScope, long genRow) =>
        Hash(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"antigravity-usage:{idScope}:{genRow}")));

    /// A Copilot envelope's own <c>id</c> when it parses as a Guid, else the hash of its line. Every other event the
    /// line emits is a <see cref="Sibling"/> of it, its suffix naming the part: <c>thinking</c>, <c>text</c>,
    /// <c>tool:{callId}</c>, <c>usage:{model}</c>, <c>session-metrics</c>, or <c>att:{assetId}</c> for an attachment.
    public static Guid CopilotRecord(string? id, string line) =>
        id is not null && Guid.TryParse(id, out var parsed) ? parsed : Hash(Encoding.UTF8.GetBytes(line));

    /// Cursor's event ids, and its lifecycle hooks' on the server, are name-based (v5) UUIDs in this namespace.
    /// Changing it orphans every stored Cursor event.
    static readonly Guid CursorNamespace = new("8b2e0c3a-b3d4-4f0a-9c0c-c43f59a5d5e1");

    /// A Cursor transcript line names nothing stable, so a block's id is its place: the v5 UUID of
    /// <c>{idScope}:line:{lineNumber}:{kind}:{blockIndex}:{eventType}</c>, the block index counting every block of
    /// the line's content.
    public static Guid CursorBlock(string idScope, int lineNumber, string kind, int blockIndex, string eventType) =>
        Uuid5(CursorNamespace, string.Create(CultureInfo.InvariantCulture, $"{idScope}:line:{lineNumber}:{kind}:{blockIndex}:{eventType}"));

    /// A Gemini message record's own `id` when it parses as a Guid (dashed on an appended record,
    /// 32 hex on a seeded one), else the hash of its line. Each part the record emits is a
    /// <see cref="Sibling"/> of it.
    public static Guid GeminiRecord(string? id, string line) =>
        id is not null && Guid.TryParse(id, out var parsed) ? parsed : Hash(Encoding.UTF8.GetBytes(line));

    /// A legacy <c>messages.jsonl</c> line, or a unified entry without an <c>id</c>: neither carries an id
    /// or a time, so the line number joins the bytes and a repeated message ("yes") is not deduped into
    /// the first.
    public static Guid VibeRecord(int lineNumber, string line) => NumberedLine(lineNumber, line);

    /// One call of a legacy assistant line, keyed by the call's own id under its line's record id.
    public static Guid VibeToolCall(Guid recordId, string callId) => Sibling(recordId, "tool:" + callId);

    /// A unified-store entry carries its own stable <c>id</c> that survives the entry moving from a
    /// journal delta into a published chunk and survives re-import, so its canonical id hashes that id
    /// rather than the surrounding bytes (which <c>updatedAt</c>/<c>generationStatus</c> churn). Scoped
    /// by a prefix so an id can never collide with another derivation's input.
    public static Guid VibeEntry(string entryId) => Hash(Encoding.UTF8.GetBytes("vibe-entry:" + entryId));

    /// Muse's event ids, and its lifecycle hooks' on the server, are name-based (v5) UUIDs in this
    /// namespace. Changing it orphans every stored Muse event.
    static readonly Guid MuseNamespace = new("86cf603c-3ec6-4cfb-b36b-9ac1d57cd367");

    /// The v5 UUID of <c>{streamId}:{recordId}</c>: a Muse record's own <c>stream.id</c> and <c>id</c>.
    public static Guid MuseRecord(string streamId, string recordId) =>
        Uuid5(MuseNamespace, string.Concat(streamId, ":", recordId));

    /// One result of a Muse tool-result batch: the record id suffixed with the call's index in the batch.
    public static Guid MuseToolResult(string streamId, string recordId, long index) =>
        MuseRecord(streamId, string.Create(CultureInfo.InvariantCulture, $"{recordId}:{index}"));

    /// Kiro's event ids, and its lifecycle hooks' on the server, are name-based (v5) UUIDs in this
    /// namespace. Changing it orphans every stored Kiro event.
    static readonly Guid KiroNamespace = new("a7e1d4c8-3b95-4f2a-9d6e-2c8b1a0f5e34");

    /// The v5 UUID of <c>{sessionId}:{key}:{kind}</c>, where the key is a message or tool-use id.
    public static Guid KiroRecord(string sessionId, string key, string kind) =>
        Uuid5(KiroNamespace, $"{sessionId}:{key}:{kind}");

    /// A Kiro event with no session or key to name it: the line, then <c>:{kind}</c>.
    public static Guid KiroFallback(string line, string kind) => Hash(Encoding.UTF8.GetBytes($"{line}:{kind}"));

    /// One per turn anchor in a stream, whatever line restates it, so a re-sent backfill dedups.
    public static Guid KiroUsage(string idScope, string messageId) => Hash(Encoding.UTF8.GetBytes($"kiro-usage:{idScope}:{messageId}"));

    /// A Grok event: <c>grok:</c>, then its update's event id.
    public static Guid Grok(string eventId) => Hash(Encoding.UTF8.GetBytes("grok:" + eventId));

    /// One model's usage from a Grok <c>turn_completed</c> update, under that update's event id.
    public static Guid GrokUsage(string eventId, string model) => Hash(Encoding.UTF8.GetBytes($"grok:{eventId}:usage:{model}"));

    /// The event id of a Grok update that carries no <c>_meta.eventId</c>: the upper-case hex of the hash of
    /// <c>{lineNumber}\n{line}</c>, which the other Grok ids then hash again.
    public static string GrokLineEventId(int lineNumber, string line) =>
        Convert.ToHexString(XxHash128.Hash(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{lineNumber}\n{line}"))));

    /// Grok Bot's entry ids, and its lifecycle hooks' on the server, are v5 UUIDs in this namespace.
    /// Changing it orphans every stored Grok Bot event.
    static readonly Guid GrokBotNamespace = new("c6ddbf36-6838-4a55-918c-e18b7701c2b0");

    /// One event of a chat entry: the v5 UUID of <c>{idScope}:{key}:{eventType}</c>, where the key is the entry
    /// id, suffixed <c>:response</c> for the answer an entry's question carries. Entry ids repeat across chats
    /// and across the sessions cut from one chat, so the scope is what keeps two sessions apart.
    public static Guid GrokBotEntry(string idScope, string key, string eventType) =>
        Uuid5(GrokBotNamespace, $"{idScope}:{key}:{eventType}");

    /// Muse Assistant's item ids, and its lifecycle hooks' on the server, are v5 UUIDs in this namespace.
    /// Changing it orphans every stored Muse Assistant event.
    static readonly Guid MuseAssistantNamespace = new("3f9c2b7e-5d41-4a0b-9e6c-8b2f1d7a4c53");

    /// One chat item: the v5 UUID of <c>{idScope}:{turnId}:{seq}</c>.
    public static Guid MuseAssistantItem(string idScope, string turnId, long seq) =>
        Uuid5(MuseAssistantNamespace, string.Create(CultureInfo.InvariantCulture, $"{idScope}:{turnId}:{seq}"));

    /// An OpenCode id hashes a key the record carries, unprefixed: a user message's own id (its text
    /// when it has none), or an assistant part's id.
    public static Guid OpenCode(string key) => Hash(Encoding.UTF8.GetBytes(key));

    /// A message's one charge. OpenCode can send a message before all of it is there, so which event came first depends
    /// on when it was sent, and the message id does not.
    public static Guid OpenCodeUsage(string messageId) => OpenCode(messageId + ":usage");

    public static Guid OpenCodeToolCall(string partId) => OpenCode(partId + ":call");

    public static Guid OpenCodeToolResult(string partId) => OpenCode(partId + ":result");

    /// An OpenCode v2 message's text or reasoning, which has no id of its own: the message id and the part's position
    /// in the message's content.
    public static Guid OpenCodeContent(string messageId, int position) =>
        OpenCode(string.Create(CultureInfo.InvariantCulture, $"{messageId}:{position}"));

    /// An OpenCode v2 tool call is keyed by its message and call id, as OpenCode keys it: a call id is unique only
    /// within its message.
    public static Guid OpenCodeCall(string messageId, string callId) => OpenCodeToolCall(messageId + "/" + callId);

    public static Guid OpenCodeCallResult(string messageId, string callId) => OpenCodeToolResult(messageId + "/" + callId);

    /// RFC 4122 name-based (v5) UUID: SHA-1 over the namespace's big-endian bytes, then the name's UTF-8.
    public static Guid Uuid5(Guid ns, string name) {
        var input = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        ns.TryWriteBytes(input, bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, input.AsSpan(16));

        // The RFC fixes SHA-1 for a v5 UUID.
#pragma warning disable CA5350
        var hash = SHA1.HashData(input);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }

    static readonly Guid PiNamespace = new("7a1c4e92-3b5d-4f86-9c2a-1e8d6b0f5a34");

    /// A Pi event: v5 under Pi's namespace over <c>{sessionId}:{scope}:{kind}</c>. An entry id is unique only
    /// within its session file, so the session id salts it; the scope is the entry id, or <c>session</c> for the
    /// header, and the kind names the event the entry produced.
    public static Guid PiEntry(string sessionId, string scope, string kind) =>
        Uuid5(PiNamespace, string.Concat(sessionId, ":", scope, ":", kind));

    /// A Pi event whose line names no entry id, or whose stream has no session id: the line's UTF-8, then <c>:{kind}</c>.
    public static Guid PiLine(string line, string kind) => Hash(Encoding.UTF8.GetBytes(string.Concat(line, ":", kind)));

    /// A Pi session header that names no session id: the line's UTF-8.
    public static Guid PiHeaderLine(string line) => Hash(Encoding.UTF8.GetBytes(line));

    static Guid NumberedLine(int lineNumber, string line) =>
        Hash(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{lineNumber} {line}")));
}
