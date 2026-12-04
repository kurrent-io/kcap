using System.Text.Json;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core.ContextLog;

namespace Capacitor.Cli.Core.Tests.Unit.ContextLog;

public partial class ContextServerToolSchemaTests {
    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Hex32();

    [Test]
    public async Task The_read_log_schema_declares_exactly_from_to_and_filter() {
        using var doc = JsonDocument.Parse(ContextServerToolSchemas.ReadLogInput);
        var names = doc.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();
        await Assert.That(names).IsEquivalentTo(new[] { "from", "to", "filter" });
    }

    /// <summary>Gemini's function declarations reject the keyword, so no level of the schema may carry it.</summary>
    [Test]
    public async Task The_read_log_schema_carries_no_additional_properties_keyword() {
        await Assert.That(ContextServerToolSchemas.ReadLogInput).DoesNotContain("additionalProperties");
    }

    [Test]
    public async Task The_filter_kinds_enum_is_the_log_item_kinds() {
        using var doc = JsonDocument.Parse(ContextServerToolSchemas.ReadLogInput);
        var kinds = doc.RootElement.GetProperty("properties").GetProperty("filter").GetProperty("properties")
            .GetProperty("kinds").GetProperty("items").GetProperty("enum").EnumerateArray().Select(e => e.GetString()!).ToArray();
        await Assert.That(kinds).IsEquivalentTo(new[] { "user_message", "agent_message", "tool_interaction", "compaction_summary", "note" });
    }

    [Test]
    public async Task The_read_log_description_teaches_reading_a_long_message_by_item_cursor() {
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("item:");
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("next_from");
        // A multi-line message keeps its lines, each after the first indented two spaces.
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("indented two spaces");
    }

    /// <summary>Some harnesses drop a server's instructions, so the tool description carries the pull workflow itself.</summary>
    [Test]
    public async Task The_read_log_description_teaches_pulling_missed_turns() {
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("not copied to you");
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("missed turns");
        await Assert.That(ContextServerToolSchemas.ReadLogDescription).Contains("only what you need");
        await Assert.That(ContextServerToolSchemas.ReadLogDescription.Length).IsLessThanOrEqualTo(560);
    }

    [Test]
    public async Task The_post_reply_schema_requires_the_turn_id_and_the_text() {
        using var doc = JsonDocument.Parse(ContextServerToolSchemas.PostReplyInput);
        var properties = doc.RootElement.GetProperty("properties");
        var required   = doc.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray();
        await Assert.That(required).IsEquivalentTo(new[] { "turn_id", "text" });
        await Assert.That(properties.EnumerateObject().Select(p => p.Name).ToArray()).IsEquivalentTo(new[] { "turn_id", "text" });
        await Assert.That(properties.GetProperty("turn_id").GetProperty("format").GetString()).IsEqualTo("uuid");
        await Assert.That(properties.GetProperty("text").GetProperty("maxLength").GetInt32()).IsEqualTo(65536);
    }

    /// <summary>Gemini's function declarations reject the keyword, so the reply schema leaves it out too.</summary>
    [Test]
    public async Task The_post_reply_schema_carries_no_additional_properties_keyword() {
        await Assert.That(ContextServerToolSchemas.PostReplyInput).DoesNotContain("additionalProperties");
    }

    [Test]
    public async Task The_server_id_is_the_prefix_plus_the_nonce() {
        await Assert.That(ContextServerWire.ServerIdFor("abc")).IsEqualTo("kcap-context-abc");
    }

    [Test]
    public async Task Nonces_are_fresh_lowercase_hex() {
        var first  = ContextServerWire.NewNonce();
        var second = ContextServerWire.NewNonce();
        await Assert.That(first).IsNotEqualTo(second);
        await Assert.That(Hex32().IsMatch(first)).IsTrue();
        await Assert.That(Hex32().IsMatch(second)).IsTrue();
    }
}
