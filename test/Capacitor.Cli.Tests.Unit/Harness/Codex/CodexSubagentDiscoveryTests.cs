using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Harness.Codex;
using Capacitor.Cli.Recording.PrDetection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Tests.Unit.Harness.Codex;

/// <summary>
/// Unit tests for <see cref="CodexSubagentDiscovery"/> — the shared discovery used by the
/// live watcher scan (<c>WatchCommand.ScanCodexSubagents</c>), the parent-exit teardown and
/// the import descendant walk: locate collab subagent rollouts in the shared
/// <c>~/.codex/sessions/YYYY/MM/DD</c> tree via their <c>session_meta</c> linkage
/// (<c>thread_source: "subagent"</c> + <c>parent_thread_id</c>), never keying a child by its
/// <c>session_id</c> field (which holds the PARENT's id — the child's own id is in <c>id</c>).
/// </summary>
public class CodexSubagentDiscoveryTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string ParentDashed = "019fec43-21ea-7542-bbde-4a9dfe352e81";
    const string ChildDashed  = "019fec44-2cff-7d70-9806-78a49595f393";
    const string OtherDashed  = "019fec44-e819-72c2-bb86-e18efa92e18c";

    static string Dashless(string dashed) => dashed.Replace("-", "");

    static string DayDir(string root) {
        var day = Path.Combine(root, "2026", "08", "10");
        Directory.CreateDirectory(day);

        return day;
    }

    static string WriteParent(string dayDir, string dashedId = ParentDashed, string cwd = "/w") {
        var path = Path.Combine(dayDir, $"rollout-2026-08-10T17-20-50-{dashedId}.jsonl");
        File.WriteAllText(path,
            "{\"timestamp\":\"2026-08-10T15:20:50.000Z\",\"type\":\"session_meta\",\"payload\":{"
          + $"\"session_id\":\"{dashedId}\",\"id\":\"{dashedId}\",\"cwd\":\"{cwd}\","
          + "\"originator\":\"codex-tui\",\"cli_version\":\"0.146.0\",\"source\":\"cli\","
          + "\"thread_source\":\"user\",\"model_provider\":\"openai\"}}\n");

        return path;
    }

    static string WriteChild(
            string dayDir,
            string dashedId       = ChildDashed,
            string parentDashedId = ParentDashed,
            string agentPath      = "/root/spec_quality",
            string nickname       = "Hegel",
            string stamp          = "2026-08-10T17-21-58"
        ) {
        var path = Path.Combine(dayDir, $"rollout-{stamp}-{dashedId}.jsonl");

        // Real 0.146.0 shape — note session_id carries the PARENT's id, the child's own id
        // is in `id`, and the subagent linkage rides thread_source + parent_thread_id.
        File.WriteAllText(path,
            "{\"timestamp\":\"2026-08-10T15:21:59.231Z\",\"type\":\"session_meta\",\"payload\":{"
          + $"\"session_id\":\"{parentDashedId}\",\"id\":\"{dashedId}\","
          + $"\"forked_from_id\":\"{parentDashedId}\",\"parent_thread_id\":\"{parentDashedId}\","
          + "\"cwd\":\"/w\",\"originator\":\"codex-tui\",\"cli_version\":\"0.146.0\","
          + "\"source\":{\"subagent\":{\"thread_spawn\":{"
          + $"\"parent_thread_id\":\"{parentDashedId}\",\"depth\":1,"
          + $"\"agent_path\":\"{agentPath}\",\"agent_nickname\":\"{nickname}\",\"agent_role\":null}}}}}},"
          + $"\"thread_source\":\"subagent\",\"agent_nickname\":\"{nickname}\","
          + $"\"agent_path\":\"{agentPath}\",\"model_provider\":\"openai\"}}}}\n");

        return path;
    }

    // ── ReadHeader ────────────────────────────────────────────────────────

    [Test]
    public async Task ReadHeader_Child_UsesOwnId_NotTheParentBearingSessionId() {
        using var tmp = new TempDir();
        var child = WriteChild(DayDir(tmp.Path));

        var (outcome, meta) = CodexSubagentDiscovery.ReadHeader(child);

        await Assert.That(outcome).IsEqualTo(CodexSubagentDiscovery.RolloutHeader.Subagent);
        await Assert.That(meta.IdDashless).IsEqualTo(Dashless(ChildDashed));
        await Assert.That(meta.ParentThreadIdDashless).IsEqualTo(Dashless(ParentDashed));
        await Assert.That(meta.AgentPath).IsEqualTo("/root/spec_quality");
        await Assert.That(meta.AgentNickname).IsEqualTo("Hegel");
    }

    [Test]
    public async Task ReadHeader_TopLevelSession_IsNotSubagent() {
        using var tmp = new TempDir();
        var parent = WriteParent(DayDir(tmp.Path));

        var (outcome, meta) = CodexSubagentDiscovery.ReadHeader(parent);

        await Assert.That(outcome).IsEqualTo(CodexSubagentDiscovery.RolloutHeader.NotSubagent);
        await Assert.That(meta.ParentThreadIdDashless).IsNull();
    }

    [Test]
    public async Task ReadHeader_MidWriteHeader_IsIndeterminate() {
        // Truncated first line (no newline yet) — could still become a valid session_meta.
        using var tmp = new TempDir();
        var path = Path.Combine(DayDir(tmp.Path), $"rollout-2026-08-10T17-21-58-{ChildDashed}.jsonl");
        File.WriteAllText(path, """{"timestamp":"2026-08-10T15:21:59.231Z","type":"session_me""");

        await Assert.That(CodexSubagentDiscovery.ReadHeader(path).Outcome)
            .IsEqualTo(CodexSubagentDiscovery.RolloutHeader.Indeterminate);
    }

    [Test]
    public async Task ReadHeader_EmptyFile_IsIndeterminate() {
        using var tmp = new TempDir();
        var path = Path.Combine(DayDir(tmp.Path), $"rollout-2026-08-10T17-21-58-{ChildDashed}.jsonl");
        File.WriteAllText(path, "");

        await Assert.That(CodexSubagentDiscovery.ReadHeader(path).Outcome)
            .IsEqualTo(CodexSubagentDiscovery.RolloutHeader.Indeterminate);
    }

    [Test]
    public async Task ReadHeader_CompleteGarbageLine_IsDefinitivelyNotSubagent() {
        // A newline-terminated first line that isn't parseable session_meta is a permanently
        // malformed file — it must classify definitively so polling callers can cache it as
        // ruled-out instead of re-opening it on every tick.
        using var tmp = new TempDir();
        var path = Path.Combine(DayDir(tmp.Path), $"rollout-2026-08-10T17-21-58-{ChildDashed}.jsonl");
        File.WriteAllText(path, "this is not json\n");

        await Assert.That(CodexSubagentDiscovery.ReadHeader(path).Outcome)
            .IsEqualTo(CodexSubagentDiscovery.RolloutHeader.NotSubagent);
    }

    [Test]
    public async Task ReadHeader_CompleteNonSessionMetaJson_IsDefinitivelyNotSubagent() {
        using var tmp = new TempDir();
        var path = Path.Combine(DayDir(tmp.Path), $"rollout-2026-08-10T17-21-58-{ChildDashed}.jsonl");
        File.WriteAllText(path, """{"type":"event_msg","payload":{"type":"task_started"}}""" + "\n");

        await Assert.That(CodexSubagentDiscovery.ReadHeader(path).Outcome)
            .IsEqualTo(CodexSubagentDiscovery.RolloutHeader.NotSubagent);
    }

    [Test]
    public async Task ReadHeader_TruncatedButCompleteJson_IsJudgedOnContent() {
        // The writer flushed the whole session_meta JSON but not the trailing newline yet —
        // parseable content wins over line-completeness.
        using var tmp = new TempDir();
        var child = WriteChild(DayDir(tmp.Path));
        var text  = File.ReadAllText(child).TrimEnd('\n');
        File.WriteAllText(child, text); // strip the newline

        await Assert.That(CodexSubagentDiscovery.ReadHeader(child).Outcome)
            .IsEqualTo(CodexSubagentDiscovery.RolloutHeader.Subagent);
    }

    // ── EnumerateSubagentRollouts ─────────────────────────────────────────

    [Test]
    public async Task EnumerateSubagentRollouts_FindsOwnChild_AndRulesOutForeigners() {
        using var tmp = new TempDir();
        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        WriteChild(day);
        var other      = WriteParent(day, dashedId: OtherDashed);                    // unrelated top-level session
        var otherChild = WriteChild(day, dashedId: "019fec46-3858-7900-9d86-c6e79b604ac5",
            parentDashedId: OtherDashed, agentPath: "/root/standards_review", nickname: "Huygens",
            stamp: "2026-08-10T17-24-12");
        var garbage = Path.Combine(day, "rollout-2026-08-10T17-25-00-019fec46-51e6-7a03-9f0b-cc6f701a9134.jsonl");
        File.WriteAllText(garbage, "not json at all\n"); // permanently malformed — must be ruled out, not re-read forever

        var ruledOut = new HashSet<string>(StringComparer.Ordinal);
        var subs     = CodexSubagentDiscovery.EnumerateSubagentRollouts(parent, Dashless(ParentDashed), ruledOut);

        await Assert.That(subs.Count).IsEqualTo(1);
        await Assert.That(subs[0].ChildDashlessId).IsEqualTo(Dashless(ChildDashed));
        await Assert.That(subs[0].AgentPath).IsEqualTo("/root/spec_quality");

        // Foreign/malformed rollouts are cached as definitive non-children; the parent's
        // own child is NOT ruled out (it stays enumerable for the teardown's fresh scan).
        await Assert.That(ruledOut.Contains(other)).IsTrue();
        await Assert.That(ruledOut.Contains(otherChild)).IsTrue();
        await Assert.That(ruledOut.Contains(garbage)).IsTrue();
        await Assert.That(ruledOut.Count).IsEqualTo(3);
    }

    [Test]
    public async Task EnumerateSubagentRollouts_MidWriteHeader_IsRetried_NotCached() {
        using var tmp = new TempDir();
        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);

        // First tick: the child rollout exists but its header line has no newline-complete
        // session_meta yet — it must be skipped WITHOUT being ruled out.
        var childPath = Path.Combine(day, $"rollout-2026-08-10T17-21-58-{ChildDashed}.jsonl");
        File.WriteAllText(childPath, """{"timestamp":"2026-08-10T15:21:59.231Z","type":"session_me""");

        var ruledOut = new HashSet<string>(StringComparer.Ordinal);
        var first    = CodexSubagentDiscovery.EnumerateSubagentRollouts(parent, Dashless(ParentDashed), ruledOut);

        await Assert.That(first.Count).IsEqualTo(0);
        await Assert.That(ruledOut.Contains(childPath)).IsFalse();

        // Second tick: header complete — now discovered.
        WriteChild(day);
        var second = CodexSubagentDiscovery.EnumerateSubagentRollouts(parent, Dashless(ParentDashed), ruledOut);

        await Assert.That(second.Count).IsEqualTo(1);
    }

    [Test]
    public async Task EnumerateSubagentRollouts_FindsChildInALaterDayDir() {
        using var tmp = new TempDir();
        var parent = WriteParent(DayDir(tmp.Path));

        // Midnight rollover: the child spawns into the NEXT day's directory.
        var nextDay = tmp.CreateDir("2026", "08", "11");
        WriteChild(nextDay, stamp: "2026-08-11T00-01-02");

        var subs = CodexSubagentDiscovery.EnumerateSubagentRollouts(parent, Dashless(ParentDashed));

        await Assert.That(subs.Count).IsEqualTo(1);
    }

    // ── EnumerateDescendantRollouts ───────────────────────────────────────

    [Test]
    public async Task EnumerateDescendantRollouts_FlattensGrandchildrenUnderTheRoot() {
        using var tmp = new TempDir();
        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        WriteChild(day);

        const string grandDashed = "019fec46-51e6-7a03-9f0b-cc6f701a9134";
        WriteChild(day, dashedId: grandDashed, parentDashedId: ChildDashed,
            agentPath: "/root/spec_quality/deep_dive", nickname: "Confucius",
            stamp: "2026-08-10T17-25-00");

        var subs = CodexSubagentDiscovery.EnumerateDescendantRollouts(parent, Dashless(ParentDashed));

        await Assert.That(subs.Count).IsEqualTo(2);
        await Assert.That(subs.Select(s => s.ChildDashlessId).ToList())
            .Contains(Dashless(ChildDashed));
        await Assert.That(subs.Select(s => s.ChildDashlessId).ToList())
            .Contains(Dashless(grandDashed));
    }

    /// <summary>One scan of the tree answers every root: each gets its own transitive descendants, a grandchild under
    /// its root, and a root with none is absent.</summary>
    [Test]
    public async Task IndexDescendants_gives_each_root_its_own_transitive_descendants() {
        using var tmp = new TempDir();
        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        var other  = WriteParent(day, OtherDashed);
        const string loneDashed  = "019fec47-0000-7000-8000-000000000001";
        const string grandDashed = "019fec46-51e6-7a03-9f0b-cc6f701a9134";
        var lone = WriteParent(day, loneDashed);
        WriteChild(day);
        WriteChild(day, dashedId: grandDashed, parentDashedId: ChildDashed, agentPath: "/root/spec_quality/deep_dive", stamp: "2026-08-10T17-25-00");
        const string otherChild = "019fec48-0000-7000-8000-000000000002";
        WriteChild(day, dashedId: otherChild, parentDashedId: OtherDashed, stamp: "2026-08-10T17-26-00");

        var index = CodexSubagentDiscovery.IndexDescendants([
            (parent, Dashless(ParentDashed)), (other, Dashless(OtherDashed)), (lone, Dashless(loneDashed)),
        ]);

        await Assert.That(index[Dashless(ParentDashed)].Select(s => s.ChildDashlessId))
            .IsEquivalentTo([Dashless(ChildDashed), Dashless(grandDashed)]);
        await Assert.That(index[Dashless(OtherDashed)].Select(s => s.ChildDashlessId)).IsEquivalentTo([Dashless(otherChild)]);
        await Assert.That(index.ContainsKey(Dashless(loneDashed))).IsFalse();
    }

    /// <summary>The index reads a tree from its earliest root's day, as the per-parent scan does, so a directory from
    /// before any of its roots, here one that cannot be read, is never entered.</summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task IndexDescendants_reads_no_day_before_its_earliest_root() {
        Skip.When(OperatingSystem.IsWindows() || Environment.UserName == "root", "file modes are not enforced");
        using var tmp = new TempDir();
        var parent = WriteParent(DayDir(tmp.Path));
        WriteChild(DayDir(tmp.Path));
        var older = Directory.CreateDirectory(Path.Combine(tmp.Path, "2025", "01", "01")).FullName;
        File.SetUnixFileMode(older, UnixFileMode.None);

        var unreadable = new List<string>();

        try {
            var index = CodexSubagentDiscovery.IndexDescendants([(parent, Dashless(ParentDashed))], (dir, _) => unreadable.Add(dir));
            await Assert.That(index[Dashless(ParentDashed)].Select(s => s.ChildDashlessId)).IsEquivalentTo([Dashless(ChildDashed)]);
            await Assert.That(unreadable).IsEmpty();
        } finally {
            File.SetUnixFileMode(older, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>A day that cannot be read is reported and passed over, and the index still finds children in the days
    /// after it.</summary>
    [Test]
    [UnsupportedOSPlatform("windows")]
    public async Task IndexDescendants_passes_over_an_unreadable_day_and_reads_the_later_ones() {
        Skip.When(OperatingSystem.IsWindows() || Environment.UserName == "root", "file modes are not enforced");
        using var tmp = new TempDir();
        var parent = WriteParent(DayDir(tmp.Path));
        var blocked = Directory.CreateDirectory(Path.Combine(tmp.Path, "2026", "08", "11")).FullName;
        WriteChild(Directory.CreateDirectory(Path.Combine(tmp.Path, "2026", "08", "12")).FullName);
        File.SetUnixFileMode(blocked, UnixFileMode.None);
        var unreadable = new List<string>();

        try {
            var index = CodexSubagentDiscovery.IndexDescendants([(parent, Dashless(ParentDashed))], (dir, _) => unreadable.Add(dir));
            await Assert.That(index[Dashless(ParentDashed)].Select(s => s.ChildDashlessId)).IsEquivalentTo([Dashless(ChildDashed)]);
            await Assert.That(unreadable).IsEquivalentTo([blocked]);
        } finally {
            File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>The child-only pass over a loaded Codex session resumes each descendant past what the server holds for
    /// it: a grandchild the server lacks goes from line 0, and a child it holds in full sends no lines.</summary>
    [Test]
    public async Task The_child_pass_delivers_only_the_codex_descendants_the_server_lacks() {
        using var tmp    = new TempDir();
        using var server = WireMockServer.Start();
        server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200));

        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        const string grandDashed = "019fec46-51e6-7a03-9f0b-cc6f701a9134";
        var child = WriteChild(day);
        var grand = WriteChild(day, dashedId: grandDashed, parentDashedId: ChildDashed, agentPath: "/root/spec_quality/deep_dive", stamp: "2026-08-10T17-25-00");
        foreach (var rollout in new[] { child, grand }) File.SetLastWriteTimeUtc(rollout, DateTime.UtcNow.AddHours(-1));

        var sid = Dashless(ParentDashed);
        server.Given(Request.Create().WithPath($"/api/sessions/{sid}/last-line").WithParam("agentId", Dashless(ChildDashed)).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("""{"last_line_number":0}"""));
        server.Given(Request.Create().WithPath($"/api/sessions/{sid}/last-line").WithParam("agentId", Dashless(grandDashed)).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(204));

        using var client = new HttpClient();
        var index = CodexSubagentDiscovery.IndexDescendants([(parent, sid)]);
        var delivered = await SessionImporter.ImportChildrenAsync(
            client, server.Url!, parent, sid, new SessionMetadata { Cwd = "/w" }, encodedCwd: null, TimeProvider.System, HarnessId.Codex,
            canonical: null, new SubagentWatermarks(client, server.Url!, TimeProvider.System, TranscriptImportLedger.Load(Config.Root)),
            giveUpOnRefusal: null, index[sid], progress: null, CancellationToken.None);

        var started = server.LogEntries.Where(e => e.RequestMessage.Path == "/hooks/subagent-start")
            .Select(e => (string)JsonNode.Parse(e.RequestMessage.Body!)!["agent_id"]!).ToList();
        var transcripts = server.LogEntries.Where(e => e.RequestMessage.Path == "/hooks/transcript")
            .Select(e => JsonNode.Parse(e.RequestMessage.Body!)!).ToList();

        await Assert.That(delivered).IsEqualTo(1);
        await Assert.That(started).Contains(Dashless(grandDashed));
        await Assert.That(transcripts.Select(t => (string)t["agent_id"]!)).IsEquivalentTo([Dashless(grandDashed)]);
        await Assert.That(transcripts.Single()["line_numbers"]!.AsArray().Select(n => (int)n!)).IsEquivalentTo([0]);
    }

    // ── Spawning calls ────────────────────────────────────────────────────

    static string Item(string payload) => $$"""{"timestamp":"2026-08-10T15:21:00.000Z","type":"response_item","payload":{{payload}}}""";

    /// <summary>An import posts every subagent's start after the whole parent transcript, so each start names the
    /// parent's spawn_agent call whose output names the agent's path; a grandchild names its ancestor's call, and an
    /// agent no spawn output names, here one whose path only another tool's output carries, names none</summary>
    [Test]
    public async Task An_imported_subagent_start_names_the_call_that_spawned_it_or_its_ancestor() {
        using var tmp    = new TempDir();
        using var server = WireMockServer.Start();
        server.Given(Request.Create().UsingAnyMethod()).RespondWith(Response.Create().WithStatusCode(200));

        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        File.AppendAllLines(parent, [
            Item("""{"type":"function_call","name":"spawn_agent","namespace":"collaboration","call_id":"call_spawn","arguments":"{\"task_name\":\"spec_quality\"}"}"""),
            Item("""{"type":"function_call_output","call_id":"call_spawn","output":"{\"task_name\":\"/root/spec_quality\"}"}"""),
            Item("""{"type":"function_call","name":"exec_command","call_id":"call_exec","arguments":"{}"}"""),
            Item("""{"type":"function_call_output","call_id":"call_exec","output":"{\"task_name\":\"/root/other\"}"}"""),
            """{"timestamp":"2026-08-10T15:22:00.000Z","type":"response_item","payload":{"type":"function_call","na""",
        ]);

        const string grandDashed = "019fec46-51e6-7a03-9f0b-cc6f701a9134";
        WriteChild(day);
        WriteChild(day, dashedId: grandDashed, parentDashedId: ChildDashed, agentPath: "/root/spec_quality/deep_dive", stamp: "2026-08-10T17-25-00");
        WriteChild(day, dashedId: OtherDashed, agentPath: "/root/other", stamp: "2026-08-10T17-26-00");

        using var client = new HttpClient();
        await SessionImporter.ImportSessionAsync(client, server.Url!, parent, Dashless(ParentDashed),
            new SessionMetadata { Cwd = "/w" }, encodedCwd: null, TimeProvider.System, vendor: HarnessId.Codex);

        var named = server.LogEntries
            .Where(e => e.RequestMessage.Path == "/hooks/subagent-start")
            .Select(e => JsonNode.Parse(e.RequestMessage.Body!)!)
            .ToDictionary(n => (string)n["agent_id"]!, n => (string?)n["spawn_call_id"]);

        await Assert.That(named).IsEquivalentTo(new Dictionary<string, string?> {
            [Dashless(ChildDashed)] = "call_spawn",
            [Dashless(grandDashed)] = "call_spawn",
            [Dashless(OtherDashed)] = null,
        });
    }

    [Test]
    public async Task A_refused_codex_subagent_stop_holds_the_resumed_parent_tail() {
        using var tmp    = new TempDir();
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/hooks/subagent-stop").UsingPost())
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(400));
        server.Given(Request.Create().UsingPost())
            .AtPriority(2).RespondWith(Response.Create().WithStatusCode(200));

        var day    = DayDir(tmp.Path);
        var parent = WriteParent(day);
        File.AppendAllLines(parent, [Item("""{"type":"message","role":"user","content":[]}""")]);
        WriteChild(day);

        using var client = new HttpClient();
        await Assert.ThrowsAsync<HttpRequestException>(async () => await SessionImporter.ImportSessionAsync(
            client, server.Url!, parent, Dashless(ParentDashed), new SessionMetadata(), encodedCwd: null,
            TimeProvider.System, vendor: HarnessId.Codex, startLine: 1, strict: true));

        await Assert.That(string.Join(" ", server.LogEntries.Select(e => e.RequestMessage.Path)))
            .IsEqualTo("/hooks/subagent-start /hooks/transcript /hooks/subagent-stop");
        foreach (var entry in server.LogEntries) {
            var body = JsonNode.Parse(entry.RequestMessage.Body!)!;
            await Assert.That(body["agent_id"]!.GetValue<string>()).IsEqualTo(Dashless(ChildDashed));
            await Assert.That(body["strict"]!.GetValue<bool>()).IsTrue();
        }
    }

    [Test]
    [Arguments("/root/a", "call_a")]
    [Arguments("/root/a/b/c", "call_a")]
    [Arguments("/root/ab", null)]
    [Arguments(null, null)]
    public async Task A_path_takes_its_own_spawning_call_or_its_nearest_ancestors(string? agentPath, string? expected) {
        var calls = new Dictionary<string, string> { ["/root/a"] = "call_a", ["/root/b"] = "call_b" };

        await Assert.That(CodexSubagentDiscovery.SpawnCallFor(calls, agentPath)).IsEqualTo(expected);
    }

    // ── CodexImportSource.DiscoverAsync filter ────────────────────────────

    [Test]
    public async Task ImportDiscovery_ExcludesSubagentAndIndeterminate_KeepsTopLevelAndMalformed() {
        // Top-level discovery must contain ONLY definitive non-subagents: a child rollout
        // imports nested under its parent (never as an unrelated top-level session), and a
        // rollout whose header can't be judged yet (actively starting mid-import) is skipped
        // for this pass instead of being imported top-level now and nested on the next run.
        // A permanently malformed header stays importable — it can never be proven a child.
        using var tmp = new TempDir();
        var day = DayDir(tmp.Path);
        WriteParent(day);
        WriteChild(day);

        const string truncatedDashed = "019fec46-3858-7900-9d86-c6e79b604ac5";
        File.WriteAllText(
            Path.Combine(day, $"rollout-2026-08-10T17-24-12-{truncatedDashed}.jsonl"),
            """{"timestamp":"2026-08-10T15:24:12.000Z","type":"session_me""");

        const string malformedDashed = "019fec46-51e6-7a03-9f0b-cc6f701a9134";
        File.WriteAllText(
            Path.Combine(day, $"rollout-2026-08-10T17-24-19-{malformedDashed}.jsonl"),
            "not json at all\n");

        var source     = new CodexImportSource(Config.Root, tmp.Path, router: new GitProviderRouter(), time: TimeProvider.System);
        var discovered = await source.DiscoverAsync(new DiscoveryFilters(null, null, null, 0), CancellationToken.None);
        var ids        = discovered.Select(d => d.SessionId).OrderBy(x => x, StringComparer.Ordinal).ToList();

        await Assert.That(ids).IsEquivalentTo(new[] {
            Dashless(ParentDashed),
            Dashless(malformedDashed),
        });
    }

    // ── AgentTypeFrom ─────────────────────────────────────────────────────

    [Test]
    [Arguments("/root/spec_quality", "Hegel", "spec_quality")]
    [Arguments("/root/a/b/implementation_feasibility", "Zeno", "implementation_feasibility")]
    [Arguments(null, "Hegel", "Hegel")]
    [Arguments(null, null, "subagent")]
    [Arguments("", "", "subagent")]
    public async Task AgentTypeFrom_PrefersPathLeaf_ThenNickname_ThenFallback(string? path, string? nickname, string expected) {
        await Assert.That(CodexSubagentDiscovery.AgentTypeFrom(path, nickname)).IsEqualTo(expected);
    }
}
