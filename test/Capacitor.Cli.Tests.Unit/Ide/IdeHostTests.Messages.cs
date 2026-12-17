using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;
using Capacitor.Client;
using Capacitor.Remote.Models;
using DynamicData;

namespace Capacitor.Cli.Tests.Unit.Ide;

public partial class IdeHostTests {
    static JsonObject Text(string text) => new() { ["text"] = text };

    static JsonObject Command(string name) => new() { ["command"] = name };

    static JsonObject FilePiece(string path) => new() { ["file"] = path };

    static JsonObject SendPieces(string agentId, params JsonObject[] pieces) => new() { ["agent_id"] = agentId, ["message"] = new JsonArray([.. pieces]) };

    static JsonObject SendShell(string agentId, string command) => new() { ["agent_id"] = agentId, ["shell"] = command };

    static JsonObject Start(string vendor, bool local, params JsonObject[] pieces) => new() {
        ["runner"] = local ? "default" : "other-box", ["local"] = local, ["repository"] = App, ["vendor"] = vendor, ["message"] = new JsonArray([.. pieces]),
    };

    static HostedAgentCommand Skill(string name) => new(name, null, null, BuiltIn: false);

    static void DaemonIs(Host host, params string[] capabilities) =>
        host.Daemon.StatusSubject.OnNext(new(AttachState.Connected, null, capabilities));

    static AgentInstanceDto Reported(string id, params string[] commands) => new() {
        AgentId = id, Status = "Running", Commands = new([.. commands.Select(name => new AgentSlashCommandDto { Name = name })]),
    };

    static async Task<string> SentAsync(Host host, JsonObject send) {
        host.Ops.QueueSendText(new SendTextResult(true, null, null, SendTextOutcomes.Delivered));
        var reply = await host.CallAsync("agents/send", send);
        await Assert.That(Outcome(reply)).IsEqualTo("delivered");
        return host.Ops.SendTextPayloads[^1].Item2;
    }

    [Test]
    [Arguments("claude", "lets start a /board for @docs/plan.md")]
    [Arguments("codex", "lets start a $board for @docs/plan.md")]
    public async Task A_message_is_written_the_way_the_agents_tool_reads_it(string vendor, string expected) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = vendor });
        DaemonIs(host, "input/1", AgentCommandsIpc.Capability);
        host.Ops.ListCommands = _ => [Skill("board")];
        await host.InitializeAsync();

        var sent = await SentAsync(host, SendPieces("a1", Text("lets start a "), Command("board"), Text(" for "), FilePiece("docs/plan.md")));

        await Assert.That(sent).IsEqualTo(expected);
    }

    /// <summary>Codex refuses a <c>$name</c> it does not have no less than a <c>/name</c>, so a word that only looked like
    /// a command stays what was typed.</summary>
    [Test]
    public async Task A_command_the_agent_does_not_list_goes_out_with_a_slash() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonIs(host, "input/1", AgentCommandsIpc.Capability);
        host.Ops.ListCommands = _ => [Skill("board")];
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendPieces("a1", Text("look in "), Command("tmp")))).IsEqualTo("look in /tmp");
    }

    [Test]
    public async Task A_file_with_a_space_is_quoted() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendPieces("a1", FilePiece("my notes.md")))).IsEqualTo("@\"my notes.md\"");
    }

    /// <summary>Claude and Codex run a message that opens with <c>!</c> in a shell, and refuse a <c>/</c> command they do
    /// not know.</summary>
    [Test]
    [Arguments("!important, read this")]
    [Arguments("/tmp is full")]
    public async Task Text_that_opens_with_a_tools_symbol_is_kept_text(string text) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendPieces("a1", Text(text)))).IsEqualTo($" {text}");
    }

    [Test]
    public async Task A_command_that_opens_a_message_has_nothing_before_it() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendPieces("a1", Text(""), Command("compact")))).IsEqualTo("/compact");
    }

    /// <summary>A list read before a skill was added would have it written as a <c>/name</c> Codex refuses.</summary>
    [Test]
    public async Task A_skill_added_after_its_list_was_read_is_still_written_as_one() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonTakesInput(host);
        host.ProbeCommands = (_, _) => [Skill("board")];
        await host.InitializeAsync();
        await host.CallAsync("agents/commands", Agent("a1"));
        host.ProbeCommands = (_, _) => [Skill("board"), Skill("review")];

        await Assert.That(await SentAsync(host, SendPieces("a1", Command("review")))).IsEqualTo("$review");
    }

    [Test]
    [Arguments("claude")]
    [Arguments("codex")]
    public async Task A_shell_command_is_typed_for_the_agents_tool_to_run(string vendor) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = vendor, HasTerminal = true });
        DaemonTakesInput(host);
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendShell("a1", " git status"))).IsEqualTo("!git status");
    }

    [Test]
    [Arguments("gemini", null, "agent", "coding_tool")]
    [Arguments("codex", false, "agent", "coding_tool")]
    [Arguments("codex", null, "agent", "not_reported")]
    [Arguments("claude", null, AgentKinds.Attached, "attached")]
    [Arguments("claude", null, "review", "participant")]
    public async Task A_shell_command_is_refused_rather_than_sent_as_text(string vendor, bool? terminal, string kind, string reason) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = vendor, HasTerminal = terminal, Kind = kind });
        DaemonTakesInput(host);
        await host.InitializeAsync();

        var refusal = await ControlRefusedAsync(await host.CallAsync("agents/send", SendShell("a1", "git status")), "unsupported");

        await Assert.That(refusal["reason"]!.GetValue<string>()).IsEqualTo(reason);
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_remote_agents_message_is_written_from_the_commands_its_daemon_reported() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { Vendor = "codex" });
        host.RemoteAgents.Cache.AddOrUpdate(Reported("r1", "board"));
        await host.InitializeAsync();

        await host.CallAsync("agents/send", SendPieces("r1", Command("board"), Text(" please")));

        await Assert.That(host.Lane.UserInputs).IsEquivalentTo([("r1", "$board please")]);
    }

    public static IEnumerable<Func<JsonObject>> UnreadableSends() => [
        () => new() { ["agent_id"] = "a1" },
        () => new() { ["agent_id"] = "a1", ["text"] = "hi", ["shell"] = "ls" },
        () => SendShell("a1", "  "),
        () => SendPieces("a1"),
        () => SendPieces("a1", Text("  ")),
        () => SendPieces("a1", new JsonObject()),
        () => SendPieces("a1", new JsonObject { ["text"] = "a", ["command"] = "b" }),
        () => SendPieces("a1", Command("two words")),
        () => SendPieces("a1", FilePiece("a\"b")),
    ];

    [Test]
    [MethodDataSource(nameof(UnreadableSends))]
    public async Task A_send_that_does_not_say_one_thing_is_refused(JsonObject send) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonTakesInput(host);
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/send", send);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Ops.SendTextCalls).IsEqualTo(0);
    }

    [Test]
    public async Task A_local_agents_commands_are_the_ones_its_daemon_lists() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonIs(host, AgentCommandsIpc.Capability);
        host.Ops.ListCommands = _ => [new("compact", "Compact the conversation", "[instructions]", BuiltIn: true)];
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("a1")))["result"]!;

        await Assert.That(JsonNode.DeepEquals(result, JsonNode.Parse(
            """{"commands":[{"name":"compact","description":"Compact the conversation","argument_hint":"[instructions]","built_in":true}]}"""))).IsTrue();
    }

    [Test]
    public async Task An_agent_its_daemon_lists_nothing_for_is_asked_through_its_tool() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { WorktreePath = Lib, AccountDirectory = "/acct" });
        DaemonIs(host);
        host.ProbeCommands = (directory, account) => [Skill($"{directory} as {account?.Directory}")];
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("a1")))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo($"{Lib} as /acct");
    }

    [Test]
    public async Task An_agent_nothing_has_listed_commands_for_says_so() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("r1")))["result"]!;

        await Assert.That(result["commands"]!.AsArray()).IsEmpty();
        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo("not_reported");
    }

    [Test]
    public async Task Commands_are_listed_before_a_start_on_this_machine_under_the_account_it_would_use() {
        using var host = new Host();
        host.Accounts[(HarnessId.Claude, "acct-1")] = new ResolvedAccount("/acct", "acct-1", "Work");
        host.ProbeCommands = (directory, account) => [Skill($"{directory} as {account?.Directory}")];
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = host.Daemon.DaemonName, ["local"] = true, ["repository"] = App, ["vendor"] = "claude", ["account_id"] = "acct-1",
        }))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo($"{App} as /acct");
    }

    /// <summary>A launch refuses an account its vendor does not hold, so a listing opens no other vendor's directory.</summary>
    [Test]
    public async Task Commands_are_not_listed_under_another_vendors_account() {
        using var host = new Host();
        host.Accounts[(HarnessId.Claude, "acct-1")] = new ResolvedAccount("/acct", "acct-1", "Work");
        await host.InitializeAsync();

        var reply = await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = host.Daemon.DaemonName, ["local"] = true, ["repository"] = App, ["vendor"] = "codex", ["account_id"] = "acct-1",
        });

        await Assert.That(reply["error"]!["data"]!["code"]!.GetValue<string>()).IsEqualTo(AccountResolution.Unavailable);
    }

    /// <summary>The daemon reads a Codex agent's skills as it starts, so a later one is only in the tool's own answer.</summary>
    [Test]
    public async Task A_skill_added_after_the_agent_started_is_still_written_as_one() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonIs(host, "input/1", AgentCommandsIpc.Capability);
        host.Ops.ListCommands = _ => [Skill("board")];
        host.ProbeCommands = (_, _) => [Skill("board"), Skill("review")];
        await host.InitializeAsync();

        await Assert.That(await SentAsync(host, SendPieces("a1", Command("review")))).IsEqualTo("$review");
    }

    [Test]
    public async Task Commands_before_a_start_on_another_machine_say_why_there_are_none() {
        using var host = new Host();
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = "other-box", ["local"] = false, ["repository"] = App, ["vendor"] = "claude",
        }))["result"]!;

        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo("other_machine");
    }

    [Test]
    public async Task A_first_message_is_written_from_the_checkouts_own_commands() {
        using var host = new Host();
        host.ProbeCommands = (directory, _) => directory == App ? [Skill("review")] : [];
        await host.InitializeAsync();
        var start = Start("codex", local: true, Command("review"), Text(" the last commit"));
        start["runner"] = host.Daemon.DaemonName;

        await host.CallAsync("agents/start", start);

        await Assert.That(host.Launch.Requests.Single().Prompt).IsEqualTo("$review the last commit");
    }

    /// <summary>A resume runs under the account that recorded the session, so its skills are that account's.</summary>
    [Test]
    public async Task A_resumes_first_message_is_written_from_its_recorded_accounts_commands() {
        using var host = Resumable(Ended() with { Vendor = "codex" });
        host.ProbeCommands = (_, account) => account?.Directory == "/home/me/.claude" ? [Skill("review")] : [];
        await host.InitializeAsync();

        await host.CallAsync("agents/start", new JsonObject {
            ["resume"] = new JsonObject { ["session_id"] = EndedId }, ["message"] = new JsonArray(Command("review")),
        });

        await Assert.That(host.Launch.Requests.Single().Prompt).IsEqualTo("$review");
    }

    [Test]
    public async Task A_start_takes_a_prompt_or_a_message_but_not_both() {
        using var host = new Host();
        await host.InitializeAsync();
        var start = Start("claude", local: true, Text("hi"));
        start["runner"] = host.Daemon.DaemonName;
        start["prompt"] = "hello";

        var reply = await host.CallAsync("agents/start", start);

        await Assert.That(reply["error"]!["code"]!.GetValue<int>()).IsEqualTo(IdeErrorCodes.InvalidParams);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    static readonly DaemonInfo OtherBox = new() { Name = "other-box", OwnerUserId = "u1", Connected = true, Version = "1.4.2" };

    static AgentRow OnOtherBox => RemoteAgent("r1") with { DaemonName = "other-box", OwnerUserId = "u1" };

    static AgentRow InWorktree => Row("a1", App) with { WorkLocation = WorkLocationText.Owned };

    static readonly AttachStatus Attaches = new(AttachState.Connected, null, ["input/2"]);

    public static IEnumerable<Func<(AgentRow Row, AttachStatus? Daemon, DaemonInfo[] Remote, string? Reason)>> Uploading() => [
        () => (InWorktree, Attaches, [], null),
        () => (InWorktree with { WorkLocation = WorkLocationText.Borrowed }, Attaches, [], "in_place"),
        () => (InWorktree with { Vendor = "codex", WorkLocation = WorkLocationText.Borrowed }, Attaches, [], null),
        () => (InWorktree, new(AttachState.Connected, null, ["input/1"]), [], "daemon_outdated"),
        () => (InWorktree, null, [], "daemon_unreachable"),
        () => (InWorktree with { Kind = AgentKinds.Attached }, Attaches, [], "attached"),
        () => (InWorktree with { Kind = "review" }, Attaches, [], "participant"),
        () => (OnOtherBox, null, [OtherBox], null),
        () => (OnOtherBox with { LaunchKind = "Review" }, null, [OtherBox], "participant"),
        () => (OnOtherBox, null, [OtherBox with { Version = "1.0.2" }], "daemon_outdated"),
        () => (OnOtherBox, null, [OtherBox with { Connected = false }], "daemon_unreachable"),
        () => (OnOtherBox, null, [OtherBox with { OwnerUserId = "u2" }], "not_yours"),
    ];

    [Test]
    [MethodDataSource(nameof(Uploading))]
    public async Task An_agent_says_whether_it_takes_uploads(AgentRow row, AttachStatus? daemon, DaemonInfo[] remote, string? reason) =>
        await Assert.That(AgentTakesMapping.From(row, daemon, remote).Uploads).IsEqualTo(new AgentTake(reason is null, reason));

    /// <summary>A daemon that comes back, or is updated, changes what its agents take without a change to their rows.</summary>
    [Test]
    public async Task What_an_agent_takes_follows_its_daemon() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(InWorktree);
        DaemonIs(host, "input/1");
        await host.InitializeAsync();
        var shown = await host.SubscribeAgentsToEveryRootAsync("agents-1");
        await Assert.That(shown["params"]!["agents"]![0]!["takes"]!["uploads"]!["reason"]!.GetValue<string>()).IsEqualTo("daemon_outdated");

        DaemonIs(host, "input/1", "input/2");
        host.Time.Advance(TimeSpan.FromMilliseconds(100));

        var changed = await host.UntilAsync(m => m["method"]?.GetValue<string>() == "agents/changed", "the change");
        await Assert.That(changed["params"]!["upserts"]![0]!["takes"]!["uploads"]!["ok"]!.GetValue<bool>()).IsTrue();
    }
}
