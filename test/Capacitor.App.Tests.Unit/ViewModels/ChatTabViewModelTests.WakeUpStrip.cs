using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.Tests.Unit.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.WakeUps;
using DynamicData;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

public partial class ChatTabViewModelTests {
    const string ScheduleCallLine = """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tw","name":"mcp__plugin_kcap_kcap-flows__schedule_wakeup","input":{"delay_minutes":5,"prompt":"Read CI"}}]}}""";
    const string ScheduleResultLine = """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tw","content":"wakeup_id: x\nfire_at: y\nScheduled."}]}}""";

    sealed class WakeUpRig : IDisposable {
        public FakeAgentDirectory Directory { get; } = new();
        public FakeWakeUpSource Source { get; } = new();
        public FakeTimeProvider StoreTime { get; } = new();
        public BehaviorSubject<string?> SessionId { get; } = new("s1");
        public PendingWakeUps Store { get; }
        public Harness H { get; }

        public WakeUpRig() {
            Store = new PendingWakeUps(Directory, Source, StoreTime);
            H = new Harness(TranscriptChat.For("claude"), sessionId: SessionId, wakeUps: Store);
        }

        public DateTimeOffset In(TimeSpan delay) => StoreTime.GetUtcNow() + delay;

        public void Hosts(string agentId, string sessionId) =>
            Directory.Rows.AddOrUpdate(AgentRow.FromLocal(Agent(agentId, "claude", hasTerminal: true, sessionId: sessionId), new RepoIdentity("path:/repo", "repo")));

        public void Dispose() {
            Store.Dispose();
            Directory.Dispose();
            SessionId.Dispose();
        }
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_strip_shows_the_sessions_pending_wake_up() {
        await RunOnUiAsync(async () => {
            using var rig = new WakeUpRig();
            rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));

            rig.Hosts("a1", "s1");

            await WaitUntilAsync(() => rig.H.Chat.WakeUps.HasRows, what: "the strip");
            await Assert.That(rig.H.Chat.WakeUps.HeaderText).StartsWith("Wake-up in ");
            await Assert.That(rig.H.Chat.WakeUps.Rows.Single().Summary).IsEqualTo("Read CI");
            await rig.H.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_transcript_schedule_result_reads_the_session_again() {
        await RunOnUiAsync(async () => {
            using var rig = new WakeUpRig();
            rig.Hosts("a1", "s1");
            await WaitUntilAsync(() => rig.Source.Reads.Count == 1, what: "the first read");

            await rig.H.PushAsync(Dto(Tmp.CreateFile("w.jsonl", [ScheduleCallLine, ScheduleResultLine])) with { SessionId = "s1" });

            await WaitUntilAsync(() => rig.Source.Reads.Count == 2, what: "the read the transcript asked for");
            await Assert.That(rig.Source.Reads[1]).IsEqualTo("s1");
            await rig.H.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_session_id_change_swaps_the_strip() {
        await RunOnUiAsync(async () => {
            using var rig = new WakeUpRig();
            rig.Source.Respond = (session, _) => Task.FromResult(
                FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), session == "s1" ? "First" : "Second")));
            rig.Hosts("a1", "s1");
            rig.Hosts("a2", "s2");
            await WaitUntilAsync(() => rig.Store.Current.Count == 2, what: "both listings");
            await WaitUntilAsync(() => rig.H.Chat.WakeUps.HasRows, what: "the strip");
            await Assert.That(rig.H.Chat.WakeUps.Rows.Single().Summary).IsEqualTo("First");

            rig.SessionId.OnNext("s2");

            await WaitUntilAsync(() => rig.H.Chat.WakeUps.Rows.SingleOrDefault()?.Summary == "Second", what: "the second session's strip");
            await Assert.That(rig.H.Chat.WakeUps.Count).IsEqualTo(1);
            await rig.H.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_status_card_carries_the_wake_up_fact() {
        await RunOnUiAsync(async () => {
            using var rig = new WakeUpRig();
            await rig.H.PushAsync(Dto(Tmp.CreateFile("w.jsonl", [UserLine])) with { SessionId = "s1", AwaitingInput = true });
            rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));

            rig.Hosts("a1", "s1");

            await WaitUntilAsync(() => rig.H.Chat.WakeUps.HasRows, what: "the strip");
            await Assert.That(rig.H.Chat.AgentStatus.Tip).Contains("Wake-up at ");
            await rig.H.TeardownAsync();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task The_strip_clears_when_the_wake_up_settles() {
        await RunOnUiAsync(async () => {
            using var rig = new WakeUpRig();
            rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
            rig.Hosts("a1", "s1");
            await WaitUntilAsync(() => rig.H.Chat.WakeUps.HasRows, what: "the strip");

            rig.Source.Answer(new SessionWakeUpsRead(SessionWakeUpsReadKind.Ready, []));
            rig.Store.Refresh("s1");

            await WaitUntilAsync(() => !rig.H.Chat.WakeUps.HasRows, what: "the strip gone");
            await Assert.That(rig.H.Chat.AgentStatus.Tip).DoesNotContain("Wake-up");
            await rig.H.TeardownAsync();
        });
    }
}
