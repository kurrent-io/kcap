using System.Text;
using System.IO.Compression;
using System.Runtime.Versioning;
using Capacitor.Cli.Recording.Harness.MistralVibe;

namespace Capacitor.Cli.Recording.Tests.Unit.Harness.MistralVibe;

public class MistralVibeUnifiedStoreTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    // Layout and record shapes as vibe 2.26.0's store writes them: snake_case store documents,
    // camelCase history entries.
    const string Generation = "0000000000000001";

    static string Message(string id, string role, string text, string status = "completed") =>
        "{\"type\":\"message\",\"id\":\"" + id + "\",\"role\":\"" + role + "\",\"content\":[{\"type\":\"text\",\"text\":\"" + text
      + "\"}],\"createdAt\":1000,\"generationStatus\":\"" + status + "\"}";

    static string Effect(string id, string status, string state) =>
        "{\"type\":\"effect\",\"id\":\"" + id + "\",\"createdAt\":2000,\"generationStatus\":\"" + status
      + "\",\"detail\":{\"kind\":\"shell\",\"toolName\":\"file_system.bash\",\"input\":{\"command\":\"ls\"}},\"state\":" + state + "}";

    static string Delta(long sequence, params string[] ops) =>
        "{\"type\":\"projection_delta\",\"sequence\":" + sequence + ",\"payload\":{\"watermark\":1,\"delta\":[" + string.Join(",", ops) + "]}}";

    static string Append(string entry)              => "{\"op\":\"append_entry\",\"entry\":" + entry + "}";
    static string Replace(string id, string entry)  => "{\"op\":\"replace_entry\",\"id\":\"" + id + "\",\"entry\":" + entry + "}";
    static string Remove(string id)                 => "{\"op\":\"remove_entry\",\"id\":\"" + id + "\"}";
    const string Envelope = """{"op":"set_envelope","state":{}}""";

    void Publish(string session, string projectionState, string journalSegment = "journal/0000000000000002.jsonl", long firstSequence = 2) {
        Tmp.CreateFile($"{session}/CURRENT", "{\"generation\":\"" + Generation + "\",\"snapshot_sequence\":" + (firstSequence - 1) + "}");
        Tmp.CreateFile($"{session}/generations/{Generation}/manifest.json",
            "{\"projection_state\":" + projectionState + ",\"recovery_journal_segment\":{\"path\":\"" + journalSegment + "\",\"first_sequence\":" + firstSequence + "}}");
    }

    void PublishInline(string session, params string[] entries) {
        Publish(session, """{"path":"projection-state.json","sha256":"x"}""");
        Tmp.CreateFile($"{session}/generations/{Generation}/projection-state.json",
            "{\"snapshot\":{\"history\":{\"entries\":[" + string.Join(",", entries) + "]}}}");
    }

    [Test]
    [Arguments("generations/{0}/projection-state.json")]
    [Arguments("generations/{0}/manifest.json")]
    [Arguments("CURRENT")]
    [Arguments("generations/{0}")]
    [Arguments("journal")]
    [Arguments("journal/0000000000000002.jsonl")]
    [UnsupportedOSPlatform("windows")]
    public async Task A_file_that_cannot_be_read_makes_the_session_partial(string file) {
        Skip.Unless(!OperatingSystem.IsWindows() && !Environment.IsPrivilegedProcess, "needs POSIX permissions and an unprivileged user");
        PublishInline("s", Message("m1", "user", "list files"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", "");
        await Assert.That(MistralVibeUnifiedStore.Read(Tmp.PathTo("s")).Partial).IsFalse();

        File.SetUnixFileMode(Tmp.PathTo($"s/{string.Format(file, Generation)}"), UnixFileMode.None);

        await Assert.That(MistralVibeUnifiedStore.Read(Tmp.PathTo("s")).Partial).IsTrue();
    }

    /// <summary>Vibe publishes a new generation while the old one is being read, and the journal holds only what follows
    /// it. A part in a shape kcap does not know has to show as a failure too, not as a shorter session.</summary>
    [Test]
    [Arguments("../../CURRENT", "{")]
    [Arguments("../../CURRENT", "{}")]
    [Arguments("manifest.json", null)]
    [Arguments("projection-state.json", null)]
    [Arguments("projection-state.json", "{")]
    [Arguments("projection-state.json", "{}")]
    [Arguments("projection-state.json", """{"snapshot":{}}""")]
    [Arguments("manifest.json", "{}")]
    [Arguments("manifest.json", """{"projection_state":{"path":"projection-state.json"}}""")]
    [Arguments("manifest.json", """{"projection_state":{"path":"projection-state.json"},"recovery_journal_segment":{}}""")]
    [Arguments("manifest.json", """{"projection_state":{"path":"projection-state.json","chunks":["odd"]},"recovery_journal_segment":{"path":"journal/0000000000000002.jsonl"}}""")]
    [Arguments("manifest.json", """{"projection_state":{"path":"projection-state.json","chunks":["gone"]},"recovery_journal_segment":{"path":"journal/0000000000000002.jsonl"}}""")]
    public async Task A_published_snapshot_without_its_history_makes_the_session_partial(string file, string? content) {
        PublishInline("s", Message("m1", "user", "list files"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", "");
        Tmp.CreateFile("s/chunks/odd.json", "{}");
        var path = Tmp.PathTo($"s/generations/{Generation}/{file}");
        File.Delete(path);
        if (content is not null) File.WriteAllText(path, content);

        await Assert.That(MistralVibeUnifiedStore.Read(Tmp.PathTo("s")).Partial).IsTrue();
    }

    [Test]
    public async Task Replays_the_journal_over_the_published_snapshot_and_yields_the_settled_effect() {
        PublishInline("s", Message("m1", "user", "list files"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append(Effect("effect-1", "in_progress", """{"status":"running","outputText":""}""")), Envelope),
            Delta(3, Replace("effect-1", Effect("effect-1", "completed", """{"status":"completed","outputText":"a.txt"}"""))),
        });

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("list files");
        await Assert.That(lines[1]).Contains("\"outputText\":\"a.txt\"");
    }

    [Test]
    public async Task An_entry_still_generating_is_withheld() {
        PublishInline("s", Message("m1", "user", "go"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append(Message("m2", "assistant", "half a sent", "in_progress"))),
        });

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(1);
        await Assert.That(lines[0]).Contains("\"m1\"");
    }

    /// <summary>Vibe may store a chunk under either name, and its manifest does not say which.</summary>
    [Test]
    public async Task A_compressed_chunk_reads_like_a_plain_one() {
        Publish("s", """{"path":"projection-state.json","chunks":["c1","c2"]}""");
        Tmp.CreateFile($"s/generations/{Generation}/projection-state.json", """{"snapshot":{"history":{"entries":[]}}}""");
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", "");
        Tmp.CreateFile("s/chunks/c1.json", "[" + Message("m1", "user", "plain") + "]");
        await using (var gzip = new GZipStream(File.Create(Tmp.PathTo("s/chunks/c2.json.gz")), CompressionLevel.Optimal))
            gzip.Write(Encoding.UTF8.GetBytes("[" + Message("m2", "user", "compressed") + "]"));

        var session = MistralVibeUnifiedStore.Read(Tmp.PathTo("s"));

        await Assert.That(session.Partial).IsFalse();
        await Assert.That(session.Lines.Count).IsEqualTo(2);
        await Assert.That(session.Lines[1]).Contains("compressed");
    }

    [Test]
    public async Task A_chunked_snapshot_reads_only_the_chunks_its_manifest_names() {
        Publish("s", """{"path":"projection-state.json","sha256":"x","chunks":["aaaa","bbbb"]}""");
        Tmp.CreateFile($"s/generations/{Generation}/projection-state.json", """{"snapshot":{"history":{"entries":[]}}}""");
        Tmp.CreateFile("s/chunks/aaaa.json", $"[{Message("m1", "user", "first")}]");
        Tmp.CreateFile("s/chunks/bbbb.json", $"[{Message("m2", "assistant", "second")}]");
        // The pool also holds the model checkpoint transcript and older generations' chunks.
        Tmp.CreateFile("s/chunks/cccc.json", $"[{Message("stale", "user", "from an older generation")}]");

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("first");
        await Assert.That(lines[1]).Contains("second");
    }

    [Test]
    public async Task Only_the_current_generations_journal_segment_replays() {
        PublishInline("s", Message("m1", "user", "kept"));
        Tmp.CreateFile("s/journal/0000000000000001.jsonl", new[] { Delta(1, Append(Message("old", "user", "folded already"))) });
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] { Delta(2, Append(Message("m2", "user", "new"))) });

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(string.Join("\n", lines)).DoesNotContain("folded already");
    }

    [Test]
    public async Task Remove_and_set_history_ops_reshape_the_history() {
        PublishInline("s", Message("m1", "user", "one"), Message("m2", "user", "two"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Remove("m1")),
            Delta(3, """{"op":"set_history_entries","entries":[""" + Message("m2", "user", "two") + "," + Message("m3", "user", "three") + "]}"),
        });

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("two");
        await Assert.That(lines[1]).Contains("three");
    }

    [Test]
    public async Task Without_a_published_generation_every_segment_replays_in_sequence_order() {
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] { Delta(2, Append(Message("a", "user", "two"))) });
        Tmp.CreateFile("s/journal/0000000000000010.jsonl", new[] { Delta(10, Append(Message("b", "user", "ten"))), "{\"type\":\"projection_del" });

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("two");
        await Assert.That(lines[1]).Contains("ten");
    }

    [Test]
    public async Task An_indented_snapshot_entry_still_becomes_one_line() {
        Publish("s", """{"path":"projection-state.json","sha256":"x"}""");
        Tmp.CreateFile($"s/generations/{Generation}/projection-state.json",
            "{\"snapshot\":{\"history\":{\"entries\":[\n  {\n    \"type\": \"message\", \"id\": \"m1\", \"role\": \"user\",\n    \"content\": [{\"type\": \"text\", \"text\": \"hi\"}]\n  }\n]}}}");

        var lines = MistralVibeUnifiedStore.ReadLines(Tmp.PathTo("s"));

        await Assert.That(lines.Count).IsEqualTo(1);
        await Assert.That(lines[0]).DoesNotContain("\n");
    }

    [Test]
    public async Task Detects_the_unified_store_shape() {
        Tmp.CreateFile("u/CURRENT", "{}");
        await Assert.That(MistralVibeUnifiedStore.IsUnifiedSession(Tmp.PathTo("u"))).IsTrue();
        await Assert.That(MistralVibeUnifiedStore.IsUnifiedSession(Tmp.PathTo("missing"))).IsFalse();
    }

    [Test]
    public async Task Reads_cwd_from_nested_environment_working_directory() {
        Tmp.CreateFile("m/meta.json", """{"environment":{"working_directory":"/work/repo"},"origin_directory":"/work/repo"}""");
        await Assert.That(MistralVibeUnifiedStore.ReadCwd(Tmp.PathTo("m"))).IsEqualTo("/work/repo");
    }

    // ── the live transcript the watcher tails ──────────────────────────────────────────────────

    [Test]
    public async Task Live_sync_appends_each_entry_once_as_it_finishes() {
        var live = Tmp.PathTo("live/s.jsonl");
        PublishInline("s", Message("m1", "user", "go"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append(Effect("effect-1", "in_progress", """{"status":"running","outputText":""}"""))),
        });

        MistralVibeLiveTranscript.Sync(Tmp.PathTo("s"), live, model: null);
        MistralVibeLiveTranscript.Sync(Tmp.PathTo("s"), live, model: null);
        await Assert.That(File.ReadAllLines(live).Length).IsEqualTo(1);

        File.AppendAllLines(Tmp.PathTo("s/journal/0000000000000002.jsonl"), [
            Delta(3, Replace("effect-1", Effect("effect-1", "completed", """{"status":"completed","outputText":"done"}"""))),
        ]);
        MistralVibeLiveTranscript.Sync(Tmp.PathTo("s"), live, model: null);

        var lines = File.ReadAllLines(live);
        await Assert.That(lines.Length).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("\"m1\"");
        await Assert.That(lines[1]).Contains("\"outputText\":\"done\"");
    }

    [Test]
    public async Task A_later_sync_stamps_only_the_tokens_counted_since_the_last_stamp() {
        var copy = MistralVibeLiveTranscript.PathFor(Config.Root, "s1");
        Publish("s", """{"path":"projection-state.json","sha256":"x"}""");
        Tmp.CreateFile($"s/generations/{Generation}/projection-state.json",
            "{\"snapshot\":{\"session\":{\"tokenUsage\":{\"inputTokens\":100,\"outputTokens\":10,\"cachedInputTokens\":0}},\"history\":{\"entries\":["
          + Message("m1", "user", "go") + "," + Message("a1", "assistant", "first") + "]}}}");
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", "");

        MistralVibeLiveTranscript.Sync(Tmp.PathTo("s"), copy, model: null);

        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append(Message("a2", "assistant", "resumed")),
                     """{"op":"set_envelope","state":{"session":{"tokenUsage":{"inputTokens":150,"outputTokens":15,"cachedInputTokens":0}}}}"""),
        });
        MistralVibeLiveTranscript.Sync(Tmp.PathTo("s"), copy, model: null);

        var resumed = File.ReadAllLines(copy).Single(line => line.Contains("\"a2\""));
        await Assert.That(resumed).Contains("\"kcapUsage\":{\"inputTokens\":50,\"outputTokens\":5");
    }

    /// <summary>The copy only grows, so an entry appended ahead of the history it follows would stay ahead of it.</summary>
    [Test]
    public async Task A_partial_read_adds_nothing_to_the_copy_until_the_store_reads_whole_again() {
        var live = Tmp.PathTo("live/s.jsonl");
        var seen = new Dictionary<string, (long Size, long Ticks)>();
        PublishInline("s", Message("m1", "user", "first"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] { Delta(2, Append(Message("m2", "user", "second"))) });
        var manifest = Tmp.PathTo($"s/generations/{Generation}/manifest.json");
        File.Move(manifest, manifest + ".away");

        MistralVibeLiveTranscript.Follow(Tmp.PathTo("s"), live, null);
        MistralVibeLiveTranscript.Refresh(live, seen);
        var whilePartial = File.ReadAllLines(live);

        File.Move(manifest + ".away", manifest);
        MistralVibeLiveTranscript.Refresh(live, seen);
        var lines = File.ReadAllLines(live);

        await Assert.That(whilePartial).IsEmpty();
        await Assert.That(lines.Length).IsEqualTo(2);
        await Assert.That(lines[0]).Contains("first");
        await Assert.That(lines[1]).Contains("second");
    }

    [Test]
    public async Task Refresh_follows_the_store_after_the_last_hook() {
        // The turn's closing message often completes after post_agent, when no hook is left to sync it.
        var live = Tmp.PathTo("live/s.jsonl");
        PublishInline("s", Message("m1", "user", "go"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] { Delta(2, Append(Message("m2", "assistant", "partial", "in_progress"))) });

        MistralVibeLiveTranscript.Follow(Tmp.PathTo("s"), live, model: null);
        await Assert.That(File.ReadAllLines(live).Length).IsEqualTo(1);

        File.AppendAllLines(Tmp.PathTo("s/journal/0000000000000002.jsonl"), [Delta(3, Replace("m2", Message("m2", "assistant", "done")))]);
        MistralVibeLiveTranscript.Refresh(live, []);

        var lines = File.ReadAllLines(live);
        await Assert.That(lines.Length).IsEqualTo(2);
        await Assert.That(lines[1]).Contains("done");
    }

    /// <summary>One process hosts many recorders, so what one has seen of a store can't stop another reading it.</summary>
    [Test]
    public async Task Each_recorder_keeps_its_own_record_of_the_store() {
        var live = Tmp.PathTo("live/s.jsonl");
        PublishInline("s", Message("m1", "user", "go"));
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append("""{"type":"effect","id":"effect-s","generationStatus":"completed","detail":{"kind":"subagent","toolName":"subagent.spawn","childSessionId":"child-abc123","input":{"task":"look","agent":"explore"}},"state":{"status":"completed","outputText":""}}""")),
        });
        MistralVibeLiveTranscript.Follow(Tmp.PathTo("s"), live, model: null);

        Dictionary<string, (long Size, long Ticks)> mine = [], another = [];

        await Assert.That(MistralVibeLiveTranscript.Refresh(live, mine)!.Subagents.Count).IsEqualTo(1);
        await Assert.That(MistralVibeLiveTranscript.Refresh(live, mine)).IsNull();
        await Assert.That(MistralVibeLiveTranscript.Refresh(live, another)!.Subagents.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Read_takes_the_running_token_total_and_the_spawned_subagents() {
        Publish("s", """{"path":"projection-state.json","sha256":"x"}""");
        Tmp.CreateFile($"s/generations/{Generation}/projection-state.json",
            "{\"snapshot\":{\"session\":{\"tokenUsage\":{\"inputTokens\":10,\"outputTokens\":2,\"cachedInputTokens\":0}},\"history\":{\"entries\":[" + Message("m1", "user", "go") + "]}}}");
        Tmp.CreateFile("s/journal/0000000000000002.jsonl", new[] {
            Delta(2, Append("""{"type":"effect","id":"effect-s","generationStatus":"completed","detail":{"kind":"subagent","toolName":"subagent.spawn","childSessionId":"child-abc123","input":{"task":"look","agent":"explore"}},"state":{"status":"completed","outputText":""}}"""),
                     """{"op":"set_envelope","state":{"session":{"tokenUsage":{"inputTokens":90,"outputTokens":7,"cachedInputTokens":40}}}}"""),
        });

        var session = MistralVibeUnifiedStore.Read(Tmp.PathTo("s"));

        await Assert.That(session.Usage).IsEqualTo(new MistralVibeTokenUsage(90, 7, 40));
        await Assert.That(session.Subagents.Single()).IsEqualTo(new MistralVibeSubagent("child-abc123", "explore"));
    }
}
