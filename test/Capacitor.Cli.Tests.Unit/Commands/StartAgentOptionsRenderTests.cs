using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class StartAgentOptionsRenderTests {
    const string Here = "m-here";

    static string Daemon(
            string name, string? machine, string vendors = """["claude","codex"]""", int active = 1, int max = 4, bool connected = true,
            string repos = """["/src/kcap"]""") =>
        $$"""{"name":"{{name}}","platform":"darwin","connected":{{(connected ? "true" : "false")}},"machine_id":{{(machine is null ? "null" : $"\"{machine}\"")}},"active_agents":{{active}},"max_agents":{{max}},"supported_vendors":{{vendors}},"repo_paths":{{repos}}}""";

    static (string Text, bool IsError) Render(string body, string? machine = Here, string? driver = "claude") =>
        StartAgentOptionsTool.Render(200, body, machine, driver);

    [Test]
    public async Task A_daemon_on_this_machine_lists_its_room_and_harnesses_and_asks_for_a_choice() {
        var (text, isError) = Render($"[{Daemon("mac-studio", Here)}]");

        await Assert.That(isError).IsFalse();
        await Assert.That(text).StartsWith("harness running this session: claude\n");
        await Assert.That(text).Contains("- mac-studio (darwin): 1 of 4 agent slots in use; harnesses: claude, codex\n");
        await Assert.That(text).EndsWith(StartAgentOptionsTool.AskForHarness);
        await Assert.That(text).DoesNotContain(StartAgentOptionsTool.ElsewhereHeading);
        await Assert.That(text).DoesNotContain("Several daemons");
    }

    /// <summary>This machine's daemons come first and stay the choice; another machine's are listed
    /// apart, with the repositories a start there may name.</summary>
    [Test]
    public async Task Daemons_on_other_machines_are_listed_apart_for_an_explicit_request() {
        var (text, _) = Render($"[{Daemon("mac-studio", Here)},{Daemon("laptop", "m-other", repos: """["/src/kcap","/src/web"]""")}]");

        var heading = text.IndexOf(StartAgentOptionsTool.ElsewhereHeading, StringComparison.Ordinal);

        await Assert.That(heading).IsGreaterThan(text.IndexOf(StartAgentOptionsTool.AskForHarness, StringComparison.Ordinal));
        await Assert.That(text[..heading]).DoesNotContain("laptop");
        await Assert.That(text[heading..]).Contains("- laptop (darwin): 1 of 4 agent slots in use; harnesses: claude, codex\n  repositories:\n  - /src/kcap\n  - /src/web");
        await Assert.That(text[heading..]).DoesNotContain("mac-studio");
    }

    [Test]
    public async Task A_long_repository_list_is_cut_and_says_how_many_are_left_out() {
        var repos = "[" + string.Join(",", Enumerable.Range(0, StartAgentOptionsTool.MaxListedRepositories + 2).Select(i => $"\"/src/r{i}\"")) + "]";

        var (text, _) = Render($"[{Daemon("laptop", "m-other", repos: repos)}]");

        await Assert.That(text).Contains($"/src/r{StartAgentOptionsTool.MaxListedRepositories - 1}\n");
        await Assert.That(text).DoesNotContain($"/src/r{StartAgentOptionsTool.MaxListedRepositories}\n");
        await Assert.That(text).Contains("(2 more; a start in an unlisted path is refused with the full list)");
    }

    [Test]
    public async Task A_remote_daemon_with_no_repositories_says_a_start_there_is_refused() {
        var (text, _) = Render($"[{Daemon("laptop", "m-other", repos: "[]")}]");

        await Assert.That(text).Contains("repositories: none reported, so a start there is refused");
    }

    [Test]
    public async Task No_daemon_here_says_start_agent_would_be_refused_and_how_to_start_one() {
        var (text, isError) = Render($"[{Daemon("laptop", "m-other")},{Daemon("old", null)}]");

        await Assert.That(isError).IsFalse();
        await Assert.That(text).Contains("No daemon of yours is connected on this machine");
        await Assert.That(text).Contains("`kcap daemon start -d`");
        await Assert.That(text).Contains(StartAgentOptionsTool.ElsewhereHeading);
        await Assert.That(text).Contains("- laptop (darwin)");
        await Assert.That(text).Contains("- old (darwin): 1 of 4 agent slots in use; harnesses: claude, codex (its machine is not reported: the daemon is too old)");
        await Assert.That(text).DoesNotContain(StartAgentOptionsTool.AskForHarness);
    }

    [Test]
    public async Task A_disconnected_daemon_on_this_machine_does_not_count() {
        var (text, _) = Render($"[{Daemon("mac-studio", Here, connected: false)}]");

        await Assert.That(text).Contains("No daemon of yours is connected on this machine");
    }

    [Test]
    public async Task A_machine_where_no_daemon_ever_ran_says_so_without_reading_the_list() {
        var (text, isError) = Render($"[{Daemon("laptop", "m-other")}]", machine: null);

        await Assert.That(isError).IsFalse();
        await Assert.That(text).Contains(StartAgentOptionsTool.NoMachineId);
        await Assert.That(text).Contains("- laptop (darwin)");
    }

    [Test]
    public async Task A_full_daemon_is_called_at_capacity() {
        var (text, _) = Render($"[{Daemon("mac-studio", Here, active: 4, max: 4)}]");

        await Assert.That(text).Contains("- mac-studio (darwin): at capacity (4 of 4 agent slots in use)");
    }

    /// <summary>A daemon configured with 0 has no limit, so it is never at capacity.</summary>
    [Test]
    public async Task A_daemon_with_no_limit_is_never_at_capacity() {
        var (text, _) = Render($"[{Daemon("mac-studio", Here, active: 7, max: 0)}]");

        await Assert.That(text).Contains("- mac-studio (darwin): 7 agents running, no limit;");
        await Assert.That(text).DoesNotContain("at capacity");
    }

    /// <summary>The server runs a hosted caller's start on the daemon hosting it and ignores
    /// <c>daemon</c>, so a hosted caller is never asked to choose one.</summary>
    [Test]
    public async Task A_hosted_caller_is_never_asked_to_choose_a_daemon() {
        var (text, _) = StartAgentOptionsTool.Render(200, $"[{Daemon("a", Here)},{Daemon("b", Here)}]", Here, "claude", "a1b2c3d4");

        await Assert.That(text).Contains(StartAgentOptionsTool.HostedCaller);
        await Assert.That(text).DoesNotContain("pass it as daemon");
        await Assert.That(text).EndsWith(StartAgentOptionsTool.AskForHarness);
    }

    /// <summary>A hosted caller always has a hosting daemon, so a list this machine cannot place is
    /// never read as a start that would be refused.</summary>
    [Test]
    [Arguments(Here)]
    [Arguments(null)]
    public async Task A_hosted_caller_whose_daemon_is_unlisted_is_not_told_the_start_would_be_refused(string? machine) {
        var (text, isError) = StartAgentOptionsTool.Render(200, $"[{Daemon("laptop", "m-other")}]", machine, "claude", "a1b2c3d4");

        await Assert.That(isError).IsFalse();
        await Assert.That(text).Contains(StartAgentOptionsTool.HostingDaemonUnlisted);
        await Assert.That(text).DoesNotContain("would be refused");
    }

    [Test]
    public async Task Several_daemons_here_ask_for_a_daemon_too() {
        var (text, _) = Render($"[{Daemon("a", Here)},{Daemon("b", Here)}]");

        await Assert.That(text).Contains("Several daemons run here: ask the user which one, and pass it as daemon.");
    }

    /// <summary>A null list is a daemon older than the field, which is not the same as one that hosts nothing.</summary>
    [Test]
    public async Task Missing_and_empty_harness_lists_read_differently() {
        var missing = Render($"[{Daemon("mac-studio", Here, vendors: "null")}]").Text;
        var empty   = Render($"[{Daemon("mac-studio", Here, vendors: "[]")}]").Text;

        await Assert.That(missing).Contains("harnesses: not reported");
        await Assert.That(empty).Contains("harnesses: none");
    }

    [Test]
    public async Task An_unknown_driver_is_named_as_unknown() {
        await Assert.That(Render($"[{Daemon("mac-studio", Here)}]", driver: null).Text)
            .StartsWith("harness running this session: unknown\n");
    }

    [Test]
    [Arguments("not json")]
    [Arguments("{}")]
    public async Task A_body_that_is_not_a_list_is_unreadable(string body) {
        var (text, isError) = Render(body);

        await Assert.That(isError).IsTrue();
        await Assert.That(text).IsEqualTo(StartAgentOptionsTool.UnreadableAnswer);
    }

    [Test]
    public async Task A_failed_status_is_an_error() {
        var (text, isError) = StartAgentOptionsTool.Render(500, "boom", Here, "claude");

        await Assert.That(isError).IsTrue();
        await Assert.That(text).IsEqualTo("Error: HTTP 500 — boom");
    }
}
