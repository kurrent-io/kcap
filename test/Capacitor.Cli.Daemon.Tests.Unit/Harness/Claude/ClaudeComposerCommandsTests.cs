using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

public class ClaudeComposerCommandsTests {
    static ClaudeCommand Command(string name, bool builtIn, params string[] aliases) =>
        new(new HostedAgentCommand(name, null, null), aliases, builtIn);

    /// <summary>What a Claude that marks its built-ins lists, cut down to the cases the rule tells apart.</summary>
    static readonly IReadOnlyList<ClaudeCommand> Listed = [
        Command("compact", builtIn: true),
        Command("context", builtIn: true),
        Command("model", builtIn: true),
        Command("config", builtIn: true, "settings"),
        Command("clear", builtIn: true, "reset", "new"),
        Command("kcap:recap", builtIn: false),
        Command("deploy-notes", builtIn: false),
    ];

    static readonly IReadOnlyList<ClaudeCommand> Empty = [];

    /// <summary>What a listing gives when Claude could not be asked.</summary>
    static IReadOnlyList<ClaudeCommand>? Failed => null;

    /// <summary>Answers each listing with the next list given, and the last one from then on.</summary>
    sealed class Lists(params IReadOnlyList<ClaudeCommand>?[] answers) {
        int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<IReadOnlyList<ClaudeCommand>?> Next(CancellationToken _) =>
            Task.FromResult(answers[Math.Min(Interlocked.Increment(ref _calls) - 1, answers.Length - 1)]);

        /// <summary>A listing again after a failure starts behind the refusal, off the caller.</summary>
        public async Task ListedAsync(int calls) {
            for (var waited = 0; Calls < calls && waited < 500; waited++) await Task.Delay(10);
        }
    }

    static async Task<ClaudeComposerCommands> Listing(Lists lists, TimeProvider? time = null) {
        var commands = new ClaudeComposerCommands(lists.Next, time ?? TimeProvider.System);
        await commands.Refresh(CancellationToken.None);

        return commands;
    }

    [Test]
    [Arguments("/kcap:recap 4f2a")]
    [Arguments("/deploy-notes")]
    [Arguments("/compact")]
    [Arguments("/compact keep the plan")]
    [Arguments("/context")]
    [Arguments("  /context")]
    public async Task A_skill_and_the_built_ins_seen_to_write_their_row_are_pasted(string text) {
        var commands = await Listing(new Lists(Listed));

        await Assert.That(await commands.RefusalAsync(text, CancellationToken.None)).IsNull();
    }

    [Test]
    [Arguments("/model")]
    [Arguments("/model opus")]
    [Arguments("/model\nopus please")]
    [Arguments("/config")]
    [Arguments("/settings")]
    [Arguments("/clear")]
    [Arguments("/new")]
    public async Task Any_other_built_in_is_terminal_only_by_its_name_or_an_alias(string text) {
        var commands = await Listing(new Lists(Listed));

        await Assert.That(await commands.RefusalAsync(text, CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
    }

    /// <summary>The quit commands stay with the terminal: the process ends, and its input log with it.</summary>
    [Test]
    [Arguments("look at /model later")]
    [Arguments("/Users/me/notes.md is out of date")]
    [Arguments("/")]
    [Arguments("/ model")]
    [Arguments("/exit")]
    [Arguments("/quit")]
    public async Task Text_that_is_not_a_command_to_judge_is_pasted_without_listing(string text) {
        var lists    = new Lists(Listed);
        var commands = await Listing(lists);

        await Assert.That(await commands.RefusalAsync(text, CancellationToken.None)).IsNull();
        await Assert.That(lists.Calls).IsEqualTo(1);
    }

    /// <summary>A headless Claude leaves out the built-ins that only make sense with a screen, /status among them.</summary>
    [Test]
    public async Task An_unlisted_name_is_listed_once_more_then_refused_without_listing_again() {
        var lists    = new Lists(Listed);
        var commands = await Listing(lists);

        await Assert.That(await commands.RefusalAsync("/status", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
        await Assert.That(lists.Calls).IsEqualTo(2);

        await Assert.That(await commands.RefusalAsync("/status", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
        await Assert.That(lists.Calls).IsEqualTo(2);
    }

    [Test]
    public async Task A_skill_added_since_the_last_listing_is_pasted() {
        IReadOnlyList<ClaudeCommand> added = [.. Listed, Command("release-notes", builtIn: false)];
        var lists = new Lists(Listed, added);
        var commands = await Listing(lists);

        await Assert.That(await commands.RefusalAsync("/release-notes", CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task A_Claude_that_marks_no_built_in_has_every_command_pasted() {
        IReadOnlyList<ClaudeCommand> plain = [.. Listed.Select(c => c with { BuiltIn = false })];
        var unmarked = await Listing(new Lists(plain));
        var none     = await Listing(new Lists(Empty));

        await Assert.That(await unmarked.RefusalAsync("/model opus", CancellationToken.None)).IsNull();
        await Assert.That(await none.RefusalAsync("/model opus", CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task A_listing_that_comes_back_empty_keeps_the_one_before() {
        var lists    = new Lists(Listed, Empty);
        var commands = await Listing(lists);
        await commands.Refresh(CancellationToken.None);

        await Assert.That(lists.Calls).IsEqualTo(2);
        await Assert.That(await commands.RefusalAsync("/model", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
    }

    /// <summary>A Claude that could not be asked gives no list to tell a built-in from a skill by. Waiting on another
    /// listing would hold the daemon's dispatch, so it is asked again behind the refusal.</summary>
    [Test]
    [Arguments("/kcap:recap")]
    [Arguments("/model opus")]
    public async Task A_listing_that_failed_refuses_every_command_and_lists_again_behind_it(string text) {
        var lists    = new Lists(Failed);
        var commands = await Listing(lists);

        await Assert.That(await commands.RefusalAsync(text, CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Unlisted);
        await lists.ListedAsync(2);
        await Assert.That(lists.Calls).IsEqualTo(2);
    }

    /// <summary>Each listing starts Claude, so commands sent while one is running wait on it rather than start more.</summary>
    [Test]
    public async Task Commands_sent_while_a_listing_runs_again_start_no_other() {
        var calls    = 0;
        var entered  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relisted = new TaskCompletionSource<IReadOnlyList<ClaudeCommand>?>();
        var commands = new ClaudeComposerCommands(_ => {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(Failed);

            entered.TrySetResult();
            return relisted.Task;
        }, TimeProvider.System);
        await commands.Refresh(CancellationToken.None);

        var refusals = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => commands.RefusalAsync("/kcap:recap", CancellationToken.None))));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Long enough for a second listing, had one started, to have counted.
        await Task.Delay(50);

        await Assert.That(refusals.Distinct()).IsEquivalentTo(new string?[] { ITerminalOnlyCommands.Unlisted });
        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(2);
        relisted.SetResult(Listed);
    }

    [Test]
    public async Task A_command_sent_again_once_the_listing_answers_is_judged_by_the_answer() {
        var commands = await Listing(new Lists(Failed, Listed));

        await Assert.That(await commands.RefusalAsync("/kcap:recap", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Unlisted);
        await Assert.That(await commands.RefusalAsync("/kcap:recap", CancellationToken.None)).IsNull();
        await Assert.That(await commands.RefusalAsync("/model", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
    }

    /// <summary>Retrying the command is what the refusal asks for, so each retry lists again until one answers.</summary>
    [Test]
    public async Task The_same_command_retried_after_failed_listings_lists_again_each_time() {
        var lists    = new Lists(Failed, Failed, Failed, Listed);
        var commands = await Listing(lists);

        for (var refused = 0; refused < 3; refused++)
            await Assert.That(await commands.RefusalAsync("/kcap:recap", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Unlisted);
        await Assert.That(await commands.RefusalAsync("/kcap:recap", CancellationToken.None)).IsNull();
        await Assert.That(lists.Calls).IsEqualTo(4);
    }

    [Test]
    public async Task A_listing_that_fails_keeps_the_one_before() {
        var lists    = new Lists(Listed, Failed);
        var commands = await Listing(lists);
        await commands.Refresh(CancellationToken.None);

        await Assert.That(lists.Calls).IsEqualTo(2);
        await Assert.That(await commands.RefusalAsync("/model", CancellationToken.None)).IsEqualTo(ITerminalOnlyCommands.Refusal);
        await Assert.That(await commands.RefusalAsync("/kcap:recap", CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task A_listing_that_does_not_arrive_in_time_refuses_as_unlisted() {
        var time     = new FakeTimeProvider();
        var never    = new TaskCompletionSource<IReadOnlyList<ClaudeCommand>?>();
        var commands = new ClaudeComposerCommands(_ => never.Task, time);
        _ = commands.Refresh(CancellationToken.None);

        var judged = commands.RefusalAsync("/kcap:recap", CancellationToken.None);
        await Assert.That(judged.IsCompleted).IsFalse();
        time.Advance(ClaudeComposerCommands.ListWait);

        await Assert.That(await judged).IsEqualTo(ITerminalOnlyCommands.Unlisted);
    }

    /// <summary>The listing again gets what is left of the one wait, so a judgement never holds the dispatch for two.</summary>
    [Test]
    public async Task Listing_again_waits_only_for_what_is_left_of_the_one_wait() {
        var time     = new FakeTimeProvider();
        var first    = new TaskCompletionSource<IReadOnlyList<ClaudeCommand>?>();
        var never    = new TaskCompletionSource<IReadOnlyList<ClaudeCommand>?>();
        var calls    = 0;
        var commands = new ClaudeComposerCommands(_ => ++calls == 1 ? first.Task : never.Task, time);
        _ = commands.Refresh(CancellationToken.None);

        var judged = commands.RefusalAsync("/added-since", CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(6));
        first.SetResult(Listed);
        await Assert.That(calls).IsEqualTo(2);

        time.Advance(ClaudeComposerCommands.ListWait - TimeSpan.FromSeconds(6));

        await Assert.That(await judged.WaitAsync(TimeSpan.FromSeconds(5))).IsEqualTo(ITerminalOnlyCommands.Unlisted);
    }
}
