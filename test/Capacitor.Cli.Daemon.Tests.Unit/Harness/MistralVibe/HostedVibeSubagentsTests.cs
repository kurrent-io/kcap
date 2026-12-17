using Capacitor.Cli.Daemon.Harness.MistralVibe;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

[ParallelLimiter<SubprocessLimit>]
[ExcludeOn(OS.Windows)]
public class HostedVibeSubagentsTests {
    const string Session = "43556837-5370-f44a-5a5d-c290406ac0da";

    static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    [TempDir]        public required TempDir        Tmp    { get; init; }
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    /// <summary>A stand-in for kcap that writes how it was started, then <paramref name="rest"/>.</summary>
    HostedVibeSubagents Helpers(string rest, TimeProvider? time = null) {
        var script = Tmp.CreateExecutable("kcap", $"#!/bin/sh\necho \"$*\" >> '{Tmp.PathTo("calls")}'\n{rest}\n");
        var config = new DaemonConfig {
            Binaries    = TestBinaries.None,
            ServerUrl   = "http://127.0.0.1:1",
            ConfigRoot  = Config.Root,
            Profiles    = Resolutions.None(Config.Root),
            KcapCliPath = script,
        };

        return new(config, time ?? TimeProvider.System, NullLogger<HostedVibeSubagents>.Instance);
    }

    string[] Calls => File.Exists(Tmp.PathTo("calls")) ? File.ReadAllLines(Tmp.PathTo("calls")) : [];

    [Test]
    public async Task The_helper_runs_until_its_agent_is_finished_and_is_waited_for() {
        var helpers = Helpers($"cat > /dev/null\nsleep 0.3\ntouch '{Tmp.PathTo("finished")}'");

        helpers.Start("a1", "mistral-vibe", Session, "devstral");
        helpers.Start("a1", "mistral-vibe", Session, "devstral");
        await WaitHarness.PollUntilAsync(() => Calls.Length > 0);
        await helpers.FinishAgentAsync("another", Budget);
        await Assert.That(File.Exists(Tmp.PathTo("finished"))).IsFalse();

        await helpers.FinishAgentAsync("a1", Budget);

        await Assert.That(File.Exists(Tmp.PathTo("finished"))).IsTrue();
        await Assert.That(Calls).IsEquivalentTo([$"vibe-subagents {Session} devstral"]);
    }

    [Test]
    public async Task A_helper_that_dies_is_started_again_a_few_times() {
        var time    = new FakeTimeProvider();
        var helpers = Helpers("exit 1", time);

        helpers.Start("a1", "mistral-vibe", Session, null);
        await WaitHarness.PollUntilAsync(() => {
            time.Advance(TimeSpan.FromSeconds(5));

            return Calls.Length == 3;
        });

        await helpers.FinishAgentAsync("a1", Budget);
        await Assert.That(Calls.Length).IsEqualTo(3);
    }

    /// <summary>A reconnected agent binds again, which is a new chance for a helper that was given up on.</summary>
    [Test]
    public async Task A_later_bind_starts_a_helper_that_was_given_up_on() {
        var time    = new FakeTimeProvider();
        var helpers = Helpers("exit 1", time);

        helpers.Start("a1", "mistral-vibe", Session, null);
        await WaitHarness.PollUntilAsync(() => {
            time.Advance(TimeSpan.FromSeconds(5));

            return Calls.Length == 3;
        });

        // The clock stands still from here, so only a bind can start a fourth.
        await WaitHarness.PollUntilAsync(() => {
            helpers.Start("a1", "mistral-vibe", Session, null);

            return Calls.Length == 4;
        });

        await helpers.FinishAgentAsync("a1", Budget);
    }

    /// <summary>Finishing runs inside the agent's teardown, whose later steps an exception would skip.</summary>
    [Test]
    public async Task Finishing_an_agent_whose_helper_cannot_be_started_never_throws() {
        var helpers = new HostedVibeSubagents(null!, TimeProvider.System, NullLogger<HostedVibeSubagents>.Instance);

        helpers.Start("a1", "mistral-vibe", Session, null);

        await Assert.That(async () => await helpers.FinishAgentAsync("a1", Budget)).ThrowsNothing();
    }

    [Test]
    public async Task Another_vendor_gets_no_helper() {
        var helpers = Helpers("cat > /dev/null");

        helpers.Start("a1", "cursor", Session, null);
        await helpers.FinishAgentAsync("a1", Budget);

        await Assert.That(Calls).IsEmpty();
    }
}
