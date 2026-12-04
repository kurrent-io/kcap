using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// <c>list_turns</c> answers one page wrapped with the outline's length. A server that pages says so with the total
/// header and has already cut the page; one that does not sends every turn, and the tool cuts the same page itself.
/// </summary>
public class ListTurnsToolTests {
    static string Row(int index, string prompt = "p", string reply = "r") =>
        $$"""{"turn_index":{{index}},"user_prompt":"{{prompt}}","assistant_text":"{{reply}}","tools":[{"name":"Edit","count":1}],"prose":null}""";

    static string Outline(int count) => "[" + string.Join(",", Enumerable.Range(0, count).Select(i => Row(i))) + "]";

    static JsonElement Page(string body, int? total, JsonObject args, bool fullText = false) {
        args["session_id"] = "abc";
        ListTurnsTool.BuildUrl("http://srv", args, out var paging);

        return JsonElement.Parse(ListTurnsTool.ProjectPage(body, total, paging, fullText));
    }

    static int[] Indexes(JsonElement page) => [.. page.GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("turn_index").GetInt32())];

    [Test]
    public async Task Without_paging_arguments_the_url_asks_for_the_first_page() {
        var url = ListTurnsTool.BuildUrl("http://srv", new JsonObject { ["session_id"] = "a/b" }, out _);

        await Assert.That(url).IsEqualTo($"http://srv/api/sessions/a%2Fb/turns?limit={ListTurnsTool.DefaultPageSize}");
    }

    [Test]
    public async Task Last_asks_for_the_tail_without_a_default_limit() {
        var url = ListTurnsTool.BuildUrl("http://srv", new JsonObject { ["session_id"] = "abc", ["last"] = 3 }, out _);

        await Assert.That(url).IsEqualTo("http://srv/api/sessions/abc/turns?last=3");
    }

    [Test]
    public async Task Offset_and_limit_pass_through() {
        var url = ListTurnsTool.BuildUrl("http://srv", new JsonObject { ["session_id"] = "abc", ["offset"] = 40, ["limit"] = 10 }, out _);

        await Assert.That(url).IsEqualTo("http://srv/api/sessions/abc/turns?offset=40&limit=10");
    }

    [Test]
    [Arguments("offset", -1)]
    [Arguments("limit", -1)]
    [Arguments("last", -2)]
    [Arguments("limit", 0)]
    public async Task An_out_of_range_paging_argument_is_refused_by_name(string key, int value) {
        var ex = Assert.Throws<ArgumentException>(() => ListTurnsTool.BuildUrl("http://srv", new JsonObject { ["session_id"] = "abc", [key] = value }, out _));

        await Assert.That(ex.Message).Contains(key);
    }

    [Test]
    public async Task Offset_with_last_is_refused() {
        await Assert.That(() => ListTurnsTool.BuildUrl("http://srv", new JsonObject { ["session_id"] = "abc", ["offset"] = 1, ["last"] = 1 }, out _))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task Session_id_is_required() {
        var ex = Assert.Throws<ArgumentException>(() => ListTurnsTool.BuildUrl("http://srv", new JsonObject(), out _));

        await Assert.That(ex.Message).Contains("session_id");
    }

    [Test]
    public async Task A_page_the_server_cut_is_wrapped_with_its_position_in_the_whole_outline() {
        var body = "[" + string.Join(",", Row(7), Row(8), Row(9)) + "]";

        var page = Page(body, total: 10, new JsonObject { ["last"] = 3 });

        await Assert.That(page.GetProperty("total_turns").GetInt32()).IsEqualTo(10);
        await Assert.That(page.GetProperty("offset").GetInt32()).IsEqualTo(7);
        await Assert.That(page.GetProperty("next_offset").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(Indexes(page)).IsEquivalentTo([7, 8, 9], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_middle_page_names_where_the_next_one_starts() {
        var body = "[" + string.Join(",", Row(2), Row(3)) + "]";

        var page = Page(body, total: 10, new JsonObject { ["offset"] = 2, ["limit"] = 2 });

        await Assert.That(page.GetProperty("offset").GetInt32()).IsEqualTo(2);
        await Assert.That(page.GetProperty("next_offset").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task An_older_servers_whole_outline_is_cut_here() {
        var tail  = Page(Outline(30), total: null, new JsonObject { ["last"] = 2 });
        var first = Page(Outline(30), total: null, new JsonObject());

        await Assert.That(tail.GetProperty("total_turns").GetInt32()).IsEqualTo(30);
        await Assert.That(tail.GetProperty("offset").GetInt32()).IsEqualTo(28);
        await Assert.That(Indexes(tail)).IsEquivalentTo([28, 29], CollectionOrdering.Matching);

        await Assert.That(Indexes(first)).IsEquivalentTo(Enumerable.Range(0, ListTurnsTool.DefaultPageSize).ToArray(), CollectionOrdering.Matching);
        await Assert.That(first.GetProperty("next_offset").GetInt32()).IsEqualTo(ListTurnsTool.DefaultPageSize);
    }

    [Test]
    public async Task An_offset_past_the_end_is_an_empty_last_page() {
        var page = Page(Outline(5), total: null, new JsonObject { ["offset"] = 9 });

        await Assert.That(page.GetProperty("offset").GetInt32()).IsEqualTo(5);
        await Assert.That(page.GetProperty("turns").GetArrayLength()).IsEqualTo(0);
        await Assert.That(page.GetProperty("next_offset").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Long_chat_text_is_cut_unless_full_text_is_asked_for() {
        var prompt = new string('p', ListTurnsTool.TextLimit + 50);
        var reply  = new string('r', ListTurnsTool.TextLimit + 7);
        var body   = "[" + Row(0, prompt, reply) + "]";

        var cut  = Page(body, total: 1, new JsonObject()).GetProperty("turns")[0];
        var full = Page(body, total: 1, new JsonObject(), fullText: true).GetProperty("turns")[0];

        await Assert.That(cut.GetProperty("user_prompt").GetString()).IsEqualTo(new string('p', ListTurnsTool.TextLimit) + "… [50 more characters]");
        await Assert.That(cut.GetProperty("assistant_text").GetString()).EndsWith("… [7 more characters]");
        await Assert.That(cut.GetProperty("tools")[0].GetProperty("name").GetString()).IsEqualTo("Edit");
        await Assert.That(full.GetProperty("user_prompt").GetString()).IsEqualTo(prompt);
    }

    [Test]
    public async Task Cutting_never_splits_a_surrogate_pair() {
        var text = new string('a', ListTurnsTool.TextLimit - 1) + "😀" + "tail";

        var shortened = ListTurnsTool.Shorten(text);

        await Assert.That(shortened).StartsWith(new string('a', ListTurnsTool.TextLimit - 1) + "…");
    }

    [Test]
    public async Task A_body_that_is_not_an_array_is_refused() {
        await Assert.That(() => Page("""{"error":"x"}""", total: null, new JsonObject())).Throws<JsonException>();
    }
}
