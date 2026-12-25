using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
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
        DaemonIs(host, "input/1", AgentLookupIpc.Capability);
        host.Ops.QueryCommands = _ => new([Skill("board")]);
        await host.InitializeAsync();

        var sent = await SentAsync(host, SendPieces("a1", Text("lets start a "), Command("board"), Text(" for "), FilePiece("docs/plan.md")));

        await Assert.That(sent).IsEqualTo(expected);
    }

    /// <summary>Without the list a command's symbol is a guess, and a message already typed cannot be taken back.</summary>
    [Test]
    [Arguments(null, "daemon_unreachable")]
    [Arguments("input/1", "daemon_outdated")]
    public async Task A_send_naming_a_command_is_refused_when_the_daemon_cannot_list_them(string? capability, string reason) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        if (capability is not null) DaemonIs(host, capability);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", SendPieces("a1", Command("review"))), reason);
        await Assert.That(host.Ops.SendTextPayloads).IsEmpty();
    }

    /// <summary>A coding tool that could not be asked has not said the name is not a command.</summary>
    [Test]
    public async Task A_send_naming_a_command_is_refused_when_the_coding_tool_could_not_list_them() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonIs(host, "input/1", AgentLookupIpc.Capability);
        host.Ops.QueryCommands = _ => new([], AgentLookupIpc.ProbeFailed);
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", SendPieces("a1", Command("review"))), AgentLookupIpc.ProbeFailed);
        await Assert.That(host.Ops.SendTextPayloads).IsEmpty();
    }

    /// <summary>What a remote agent reported settles only the names it holds.</summary>
    [Test]
    public async Task A_send_naming_a_command_a_remote_agent_did_not_report_is_refused_when_its_daemon_cannot_be_asked() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { Vendor = "codex" });
        host.RemoteAgents.Cache.AddOrUpdate(Reported("r1", "compact"));
        await host.InitializeAsync();

        await ControlRefusedAsync(await host.CallAsync("agents/send", SendPieces("r1", Command("review"))), AgentLookupIpc.DaemonUnreachable);
        await Assert.That(host.Lane.UserInputs).IsEmpty();
    }

    [Test]
    public async Task A_start_naming_a_command_is_refused_when_the_daemon_cannot_list_them() {
        using var host = new Host();
        DaemonIs(host, "input/1");
        await host.InitializeAsync();
        var start = Start("codex", local: true, Command("review"));
        start["runner"] = host.Daemon.DaemonName;

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", start));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo(AgentLookupIpc.DaemonOutdated);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    [Test]
    public async Task A_start_naming_a_command_is_refused_when_the_coding_tool_could_not_list_them() {
        using var host = new Host();
        DaemonIs(host, "input/1", AgentLookupIpc.Capability);
        host.Ops.QueryCommands = _ => new([], AgentLookupIpc.ProbeFailed);
        await host.InitializeAsync();
        var start = Start("codex", local: true, Command("review"));
        start["runner"] = host.Daemon.DaemonName;

        var refusal = await RefusedAsync(await host.CallAsync("agents/start", start));

        await Assert.That(refusal["code"]!.GetValue<string>()).IsEqualTo(AgentLookupIpc.ProbeFailed);
        await Assert.That(host.Launch.Requests).IsEmpty();
    }

    /// <summary>Codex refuses a <c>$name</c> it does not have no less than a <c>/name</c>, so a word that only looked like
    /// a command stays what was typed.</summary>
    [Test]
    public async Task A_command_the_agent_does_not_list_goes_out_with_a_slash() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonIs(host, "input/1", AgentLookupIpc.Capability);
        host.Ops.QueryCommands = _ => new([Skill("board")]);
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

    /// <summary>A list read before a skill was added would have it written as a <c>/name</c> Codex refuses, so the daemon
    /// is told which names the message holds.</summary>
    [Test]
    public async Task A_send_asks_the_daemon_for_the_commands_it_names() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { Vendor = "codex" });
        DaemonIs(host, "input/1", AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => new([.. (query.Expected ?? []).Select(Skill)]);
        await host.InitializeAsync();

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
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => query.AgentId == "a1"
            ? new([new("compact", "Compact the conversation", "[instructions]", BuiltIn: true)])
            : new([], AgentLookupIpc.UnknownAgent);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("a1")))["result"]!;

        await Assert.That(JsonNode.DeepEquals(result, JsonNode.Parse(
            """{"commands":[{"name":"compact","description":"Compact the conversation","argument_hint":"[instructions]","built_in":true}]}"""))).IsTrue();
    }

    /// <summary>A terminal steered here is not one the daemon hosts, so it is asked about by its folder and account.</summary>
    [Test]
    public async Task An_agent_its_daemon_does_not_host_is_asked_about_by_its_folder() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App) with { WorktreePath = Lib, AccountId = "acct-1", AccountDirectory = "/acct" });
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => query.AgentId is not null
            ? new([], AgentLookupIpc.UnknownAgent)
            : new([Skill($"{query.Directory} as {query.AccountId} in {query.AccountDirectory}")]);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("a1")))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo($"{Lib} as acct-1 in /acct");
    }

    /// <summary>A launch still starting here is this computer's, which may not know its id yet.</summary>
    [Test]
    public async Task A_launch_still_starting_here_is_asked_of_this_computers_daemon_by_its_folder() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("p1", App) with { Key = "pending:p1", Origin = AgentOrigin.Pending, Status = "Starting" });
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => query.AgentId is not null ? new([], AgentLookupIpc.UnknownAgent) : new([Skill($"in {query.Directory}")]);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("p1")))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo($"in {App}");
    }

    [Test]
    [Arguments(null, "daemon_unreachable")]
    [Arguments("input/1", "daemon_outdated")]
    public async Task A_local_agents_commands_say_why_the_daemon_cannot_list_them(string? capability, string reason) {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        if (capability is not null) DaemonIs(host, capability);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("a1")))["result"]!;

        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo(reason);
        await Assert.That(host.Ops.QueryCommands).IsNull();
    }

    [Test]
    public async Task An_agent_nothing_has_listed_commands_for_says_so() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.QueryCommands = _ => new([], AgentLookupIpc.NotReported);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/commands", Agent("r1")))["result"]!;

        await Assert.That(result["commands"]!.AsArray()).IsEmpty();
        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo("not_reported");
    }

    /// <summary>A remote daemon reports its agent's list as the agent starts, so a skill added since is asked for.</summary>
    [Test]
    public async Task A_remote_agents_skill_its_report_lacks_is_asked_of_its_daemon() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1") with { Vendor = "codex" });
        host.RemoteAgents.Cache.AddOrUpdate(Reported("r1", "board"));
        CommandsQueryDto? asked = null;
        host.Lane.QueryCommands = query => { asked = query; return new([Skill("board"), Skill("review")]); };
        await host.InitializeAsync();

        await host.CallAsync("agents/send", SendPieces("r1", Command("review")));

        await Assert.That(host.Lane.UserInputs).IsEquivalentTo([("r1", "$review")]);
        await Assert.That(asked).IsEquivalentTo(new CommandsQueryDto("r1", Expected: ["review"]));
    }

    [Test]
    public async Task Commands_before_a_start_on_this_machine_are_the_daemons_for_the_account_named() {
        using var host = new Host();
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => new([Skill($"{query.Vendor} in {query.Directory} as {query.AccountId}")]);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = host.Daemon.DaemonName, ["local"] = true, ["repository"] = App, ["vendor"] = "claude", ["account_id"] = "acct-1",
        }))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo($"claude in {App} as acct-1");
    }

    [Test]
    public async Task An_account_the_daemon_refuses_is_the_reason_there_are_no_commands() {
        using var host = new Host();
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = _ => new([], AccountResolution.Unavailable);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = host.Daemon.DaemonName,
            ["local"] = true,
            ["repository"] = App,
            ["vendor"] = "codex",
            ["account_id"] = "acct-1",
        }))["result"]!;

        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo(AccountResolution.Unavailable);
    }

    [Test]
    public async Task Commands_before_a_start_on_another_machine_are_asked_of_its_daemon() {
        using var host = new Host();
        host.Lane.QueryCommands = query => query.Daemon == "other-box" && query.Directory == App ? new([Skill("review")]) : null;
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = "other-box",
            ["local"] = false,
            ["repository"] = App,
            ["vendor"] = "claude",
        }))["result"]!;

        await Assert.That(result["commands"]![0]!["name"]!.GetValue<string>()).IsEqualTo("review");
    }

    [Test]
    public async Task Commands_before_a_start_say_the_server_cannot_reach_the_daemon() {
        using var host = new Host();
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/prepare_commands", new JsonObject {
            ["runner"] = "other-box", ["local"] = false, ["repository"] = App, ["vendor"] = "claude",
        }))["result"]!;

        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo("daemon_unreachable");
    }

    [Test]
    public async Task A_first_message_is_written_from_the_checkouts_own_commands() {
        using var host = new Host();
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => query.Directory == App ? new([Skill("review")]) : new([]);
        await host.InitializeAsync();
        var start = Start("codex", local: true, Command("review"), Text(" the last commit"));
        start["runner"] = host.Daemon.DaemonName;

        await host.CallAsync("agents/start", start);

        await Assert.That(host.Launch.Requests.Single().Prompt).IsEqualTo("$review the last commit");
    }

    /// <summary>A start on another computer names its skills as that computer's daemon lists them.</summary>
    [Test]
    public async Task A_first_message_on_another_machine_is_written_from_its_daemons_commands() {
        using var host = new Host();
        host.Sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { Viewer });
        host.Lane.DaemonsHandler = () => Task.FromResult<IReadOnlyList<DaemonInfo>?>([Daemon("other-box", Viewer)]);
        host.Lane.QueryCommands = query => query.Daemon == "other-box" ? new([Skill("review")]) : null;
        await host.InitializeAsync();

        var start = Start("codex", local: false, Command("review"));
        start["runner"] = "other-box";
        await host.CallAsync("agents/start", start);

        await Assert.That(host.Launch.Requests.Single().Prompt).IsEqualTo("$review");
    }

    /// <summary>A resume runs under the account that recorded the session, so its skills are that account's.</summary>
    [Test]
    public async Task A_resumes_first_message_is_written_from_its_recorded_accounts_commands() {
        using var host = Resumable(Ended() with { Vendor = "codex" });
        DaemonIs(host, ResumeInPlaceWire.Capability, AgentLookupIpc.Capability);
        host.Ops.QueryCommands = query => query.AccountDirectory == "/home/me/.claude" ? new([Skill("review")]) : new([]);
        await host.InitializeAsync();

        await host.CallAsync("agents/start", new JsonObject {
            ["resume"] = new JsonObject { ["session_id"] = EndedId }, ["message"] = new JsonArray(Command("review")),
        });

        await Assert.That(host.Launch.Requests.Single().Prompt).IsEqualTo("$review");
    }

    [Test]
    public async Task A_local_agents_files_are_its_daemons_search_of_its_folder() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(Row("a1", App));
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryFiles = query => query.AgentId == "a1" ? new([$"{query.Query}.cs"], null) : new([], AgentLookupIpc.UnknownAgent);
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/files", new JsonObject { ["agent_id"] = "a1", ["query"] = "Picker" }))["result"]!;

        await Assert.That(JsonNode.DeepEquals(result, JsonNode.Parse("""{"paths":["Picker.cs"]}"""))).IsTrue();
    }

    [Test]
    public async Task A_remote_agents_files_say_why_its_daemon_refused() {
        using var host = new Host();
        host.Directory.Rows.AddOrUpdate(RemoteAgent("r1"));
        host.Lane.QueryFiles = query => query.AgentId == "r1" ? new([], AgentLookupIpc.FolderRefused) : null;
        await host.InitializeAsync();

        var result = (await host.CallAsync("agents/files", new JsonObject { ["agent_id"] = "r1", ["query"] = "~/" }))["result"]!;

        await Assert.That(result["paths"]!.AsArray()).IsEmpty();
        await Assert.That(result["reason"]!.GetValue<string>()).IsEqualTo(AgentLookupIpc.FolderRefused);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Files_before_a_start_are_searched_by_the_daemon_that_would_start_it(bool local) {
        using var host = new Host();
        DaemonIs(host, AgentLookupIpc.Capability);
        host.Ops.QueryFiles = query => new([$"here {query.Directory}"], null);
        host.Lane.QueryFiles = query => new([$"{query.Daemon} {query.Directory}"], null);
        await host.InitializeAsync();
        var runner = local ? host.Daemon.DaemonName : "other-box";

        var result = (await host.CallAsync("agents/prepare_files", new JsonObject {
            ["runner"] = runner,
            ["local"] = local,
            ["repository"] = App,
            ["query"] = "a",
        }))["result"]!;

        await Assert.That(result["paths"]![0]!.GetValue<string>()).IsEqualTo(local ? $"here {App}" : $"other-box {App}");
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
