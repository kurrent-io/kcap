using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli.Tests.Unit.SessionStartMemory;

/// <summary>Every harness composes its session nudges through <c>SessionNudges</c>. A hook command
/// that called the two emitters itself would skip the session-id line, and nothing else would say so:
/// its output is valid either way.</summary>
public partial class SessionNudgesCallSiteTests {
    /// <summary>Mistral Vibe's hooks have no session-start event and inject context only into a
    /// tool result; Grok reads only a user-facing <c>systemMessage</c> from its session-start hook. Neither
    /// has anywhere for a session nudge to go.</summary>
    static readonly HashSet<HarnessId> NoSessionStartChannel = [HarnessId.MistralVibe, HarnessId.Grok];

    public static IEnumerable<Func<HarnessId>> Harnesses() {
        foreach (var harness in Enum.GetValues<HarnessId>().Where(h => !NoSessionStartChannel.Contains(h)))
            yield return () => harness;
    }

    static string HookCommand(HarnessId harness) {
        var path = Path.Combine(RepoTree.Root(), "src", "Capacitor.Cli", "Commands", "Harness", $"{harness}HookCommand.cs");

        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    [Test]
    [MethodDataSource(nameof(Harnesses))]
    public async Task A_hook_command_composes_its_session_nudges_in_one_place(HarnessId harness) {
        var source = HookCommand(harness);

        await Assert.That(source).Contains($"SessionNudges.Resolve(HarnessId.{harness},")
            .Because($"{harness}HookCommand.cs must resolve its session nudges through SessionNudges");
        await Assert.That(source).DoesNotContain("WorkItemsNudgeEmitter.Resolve(");
        await Assert.That(source).DoesNotContain("PlansNudgeEmitter.Resolve(");
    }

    /// <summary>A one-shot hosted run exits before a wake-up could reach it, so the waiting guidance is asked for
    /// through the audience, which knows a headless run, never from the hosted markers alone.</summary>
    [Test]
    [MethodDataSource(nameof(Harnesses))]
    public async Task A_hook_command_asks_for_wake_ups_only_for_an_audience_that_can_be_woken(HarnessId harness) {
        var asks = WakeUpsWanted().Matches(HookCommand(harness))
            .Select(m => m.Groups[1].Value)
            .Where(a => a != "wakeUpsWanted") // a parameter handed on, checked where its caller sets it
            .ToList();

        await Assert.That(asks.All(a => a.EndsWith(".GetsWakeUps", StringComparison.Ordinal))).IsTrue()
            .Because($"{harness}HookCommand.cs passes {string.Join(", ", asks)}");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[Ww]akeUpsWanted:\s*([\w.]+)")]
    private static partial System.Text.RegularExpressions.Regex WakeUpsWanted();
}
