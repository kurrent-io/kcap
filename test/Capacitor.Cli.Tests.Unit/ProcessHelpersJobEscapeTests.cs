namespace Capacitor.Cli.Tests.Unit;

public class ProcessHelpersJobEscapeTests {
    static (int ppid, IReadOnlyList<string> names)? Chain(int pid) => pid switch {
        40 => (30, ["kcap"]),
        30 => (20, ["cmd"]),
        20 => (10, ["powershell"]),
        10 => (5, ["grok"]),
        5  => (1, ["explorer"]),
        _  => null,
    };

    [Test]
    public async Task A_job_that_never_kills_its_members_needs_no_escape() {
        var asked = false;

        var plan = ProcessHelpers.JobEscapeFor(0, () => { asked = true; return 10; });

        await Assert.That(plan).IsEqualTo((false, (int?)null));
        await Assert.That(asked).IsFalse();
    }

    [Test]
    [Arguments(ProcessHelpers.JOB_OBJECT_LIMIT_BREAKAWAY_OK, true)]
    [Arguments(ProcessHelpers.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK, false)]
    [Arguments(ProcessHelpers.JOB_OBJECT_LIMIT_BREAKAWAY_OK | ProcessHelpers.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK, false)]
    public async Task A_killing_job_uses_the_flag_only_for_explicit_breakaway(uint breakaway, bool explicitBreakaway) =>
        await Assert.That(ProcessHelpers.JobEscapeFor(ProcessHelpers.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | breakaway, () => 10))
            .IsEqualTo((explicitBreakaway, (int?)null));

    [Test]
    public async Task A_killing_job_that_forbids_breakaway_is_left_through_an_adopter() =>
        await Assert.That(ProcessHelpers.JobEscapeFor(ProcessHelpers.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, () => 10))
            .IsEqualTo((false, (int?)10));

    /// The hook's shell and every process it started are in the job; the agent that created the job is not, and no
    /// name decides it.
    [Test]
    public async Task The_adopter_is_the_nearest_ancestor_outside_the_job() =>
        await Assert.That(ProcessHelpers.NearestAncestorOutside(30, new HashSet<int> { 40, 30, 20 }, Chain)).IsEqualTo(10);

    [Test]
    public async Task A_chain_that_breaks_inside_the_job_names_no_adopter() =>
        await Assert.That(ProcessHelpers.NearestAncestorOutside(30, new HashSet<int> { 40, 30, 20, 10, 5 }, Chain)).IsNull();

    [Test]
    public async Task An_ancestor_that_cannot_be_read_is_not_adopted() =>
        await Assert.That(ProcessHelpers.NearestAncestorOutside(77, new HashSet<int>(), Chain)).IsNull();
}
