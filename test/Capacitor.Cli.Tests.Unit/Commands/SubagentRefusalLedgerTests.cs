using Capacitor.Cli.Commands;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class SubagentRefusalLedgerTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    const string Server = "https://kcap.example";

    /// <summary>Each import is a fresh process, so a refusal only counts toward the limit once it is saved and read back.</summary>
    [Test]
    public async Task A_subagent_is_given_up_on_at_the_limit_counted_across_imports() {
        var answers = new List<bool>();

        for (var run = 0; run < SubagentRefusalLedger.Limit; run++) {
            var ledger = SubagentRefusalLedger.Load(Config.Root);
            answers.Add(ledger.Refused(Server, "s1", "agent"));
            ledger.Save();
        }

        await Assert.That(answers).IsEquivalentTo([.. Enumerable.Repeat(false, SubagentRefusalLedger.Limit - 1), true]);
    }

    [Test]
    public async Task Counts_are_kept_apart_per_server_session_and_subagent() {
        var ledger = SubagentRefusalLedger.Load(Config.Root);
        for (var i = 0; i < SubagentRefusalLedger.Limit - 1; i++) ledger.Refused(Server, "s1", "agent");
        ledger.Save();

        var next = SubagentRefusalLedger.Load(Config.Root);
        await Assert.That(next.Refused("https://other.example", "s1", "agent")).IsFalse();
        await Assert.That(next.Refused(Server, "s2", "agent")).IsFalse();
        await Assert.That(next.Refused(Server, "s1", "other")).IsFalse();
        await Assert.That(next.Refused(Server, "s1", "agent")).IsTrue();
    }

    [Test]
    public async Task A_finished_session_starts_its_next_resume_with_no_refusals() {
        var ledger = SubagentRefusalLedger.Load(Config.Root);
        for (var i = 0; i < SubagentRefusalLedger.Limit - 1; i++) ledger.Refused(Server, "s1", "agent");
        ledger.Refused(Server, "s10", "agent");
        ledger.Save();

        var finishing = SubagentRefusalLedger.Load(Config.Root);
        finishing.Forget(Server, "s1");
        finishing.Save();

        var next = SubagentRefusalLedger.Load(Config.Root);
        await Assert.That(next.Refused(Server, "s1", "agent")).IsFalse();
        await Assert.That(next.Refused(Server, "s10", "agent")).IsFalse();
        await Assert.That(next.Refused(Server, "s10", "agent")).IsTrue();
    }
}
