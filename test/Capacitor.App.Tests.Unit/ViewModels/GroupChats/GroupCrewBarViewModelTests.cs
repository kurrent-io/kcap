using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// The crew bar shows an open group's agents above the composer, the main first, each with its status, its Stop and menu.
public class GroupCrewBarViewModelTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    sealed class Crew : IDisposable {
        public readonly GroupChatRig Rig;
        public readonly GroupParticipantsViewModel Participants;
        public readonly GroupTurnsViewModel Turns;
        public readonly GroupCrewBarViewModel Bar;
        public readonly Subject<System.Reactive.Unit> Ticks = new();
        public readonly List<string> Addressed = [];

        public Crew(GroupChatDetailDto? detail = null, string? listedGroup = "g1") {
            Rig = new GroupChatRig(listedGroup);
            if (detail is not null) Rig.Detail = detail;
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor);
            Turns = new GroupTurnsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, _ => { });
            Bar = new GroupCrewBarViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Participants, Turns, null,
                Addressed.Add, Rig.Time, Ticks);
        }

        public async Task ReadyAsync() {
            await Rig.ReadyAsync();
            await Until(() => Bar.IsShown);
        }

        public CrewChip Chip(string participantId) => Bar.Chips.Single(c => c.ParticipantId == participantId);

        public void Dispose() {
            Bar.Dispose();
            Turns.Dispose();
            Participants.Dispose();
            Rig.Dispose();
        }
    }

    static GroupChatParticipantDto Guest(string id, string vendor, string state = GroupChatStates.Live, bool isMain = false, string? display = null) => new() {
        ParticipantId = id, Vendor = vendor, Display = display, Model = "", IsMain = isMain, State = state, AgentId = $"agent-{id}", SessionId = $"s-{id}",
    };

    static GroupChatDetailDto Group(string main, GroupChatTurnDto[] turns, params GroupChatParticipantDto[] guests) =>
        DetailWith(main, GroupChatStates.Open, turns) with {
            Participants = [DetailWith(main).Participants[0], .. guests],
        };

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Outside_a_group_there_is_no_bar() => Run(async () => {
        using var crew = new Crew(listedGroup: null);
        crew.Rig.Connect();

        await Assert.That(crew.Bar.IsShown).IsFalse();
        await Assert.That(crew.Bar.Chips).IsEmpty();
    });

    /// The main leads whoever it is; the guests follow in the order they joined, and a guest that left is gone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_main_comes_first_then_the_guests_in_join_order() => Run(async () => {
        using var crew = new Crew(Group("codex", [],
            Guest("codex", "codex", isMain: true), Guest("gone", "gemini", GroupChatStates.Left), Guest("c2", "claude", display: "Claude 2")));
        await crew.ReadyAsync();

        await Assert.That(crew.Bar.Chips.Select(c => (c.ParticipantId, c.IsMain)))
            .IsEquivalentTo([("codex", true), ("host", false), ("c2", false)], CollectionOrdering.Matching);
        await Assert.That(crew.Chip("c2").Label).IsEqualTo("Claude 2");
    });

    public static IEnumerable<Func<(string Name, GroupChatTurnDto[] Turns, string GuestState, string Chip, string Status, CrewTone Tone, bool Stop)>> States() {
        yield return () => ("idle guest", [], GroupChatStates.Live, "codex", "idle", CrewTone.Neutral, false);
        yield return () => ("main working", [Turn(GroupChatStates.Running, "host")], GroupChatStates.Live, "host", "working 0:00", CrewTone.Active, true);
        yield return () => ("guest answering", [Turn(GroupChatStates.Running, "codex", GroupChatTurnKinds.Ask)], GroupChatStates.Live, "codex", "answering 0:00", CrewTone.Active, true);
        yield return () => ("needs an answer", [Turn(GroupChatStates.Running, "host") with { BlockedOn = GroupChatTurnBlockers.Question }], GroupChatStates.Live,
            "host", "needs your answer", CrewTone.Attention, true);
        yield return () => ("needs approval", [Turn(GroupChatStates.Running, "host") with { BlockedOn = GroupChatTurnBlockers.Permission }], GroupChatStates.Live,
            "host", "needs your approval", CrewTone.Attention, true);
        yield return () => ("held", [Turn(GroupChatStates.Held, "host")], GroupChatStates.Live, "host", "needs your approval", CrewTone.Attention, false);
        yield return () => ("queued", [Turn(GroupChatStates.Waiting, "codex", GroupChatTurnKinds.Ask)], GroupChatStates.Live, "codex", "queued #1", CrewTone.Neutral, false);
        yield return () => ("ask failed", [Turn(GroupChatStates.Failed, "codex", GroupChatTurnKinds.Ask, GroupChatTurnFailureCodes.TurnFailed)], GroupChatStates.Live,
            "codex", "couldn't answer · Retry", CrewTone.Failure, false);
        yield return () => ("main failed", [Turn(GroupChatStates.Failed, "host", reason: GroupChatTurnFailureCodes.TurnFailed)], GroupChatStates.Live,
            "host", "couldn't finish", CrewTone.Failure, false);
        yield return () => ("introducing", [Turn(GroupChatStates.Running, "codex", GroupChatTurnKinds.Introduce)], GroupChatStates.Live,
            "codex", "introducing", CrewTone.Neutral, false);
        yield return () => ("starting", [], GroupChatStates.Launching, "codex", "starting", CrewTone.Neutral, false);
        yield return () => ("offline", [], GroupChatStates.Stopped, "codex", "offline", CrewTone.Neutral, false);
        yield return () => ("join failed", [], GroupChatStates.Failed, "codex", "couldn't join", CrewTone.Failure, false);
    }

    /// Each turn and participant state reads as its short status, with Stop only while that agent runs a turn.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [MethodDataSource(nameof(States))]
    public Task A_chip_reads_its_agents_state(string name, GroupChatTurnDto[] turns, string guestState, string chip, string status, CrewTone tone, bool stop) =>
        Run(async () => {
            using var crew = new Crew(Group("host", turns, Guest("codex", "codex", guestState)));
            await crew.ReadyAsync();
            await Until(() => crew.Chip(chip).StatusText == status);

            await Assert.That((crew.Chip(chip).Tone, crew.Chip(chip).ShowsStop)).IsEqualTo((tone, stop));
        });

    /// A running chip counts its time from when the bar saw it start.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_running_chip_counts_its_time() => Run(async () => {
        using var crew = new Crew(Group("host", [Turn(GroupChatStates.Running, "host")], Guest("codex", "codex")));
        await crew.ReadyAsync();

        crew.Rig.Time.Advance(TimeSpan.FromSeconds(65));
        crew.Ticks.OnNext(System.Reactive.Unit.Default);

        await Assert.That(crew.Chip("host").StatusText).IsEqualTo("working 1:05");
    });

    /// Idle guests, and only they, are offered for folding into the "N idle" chip.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Idle_guests_fold_into_one_chip() => Run(async () => {
        using var crew = new Crew(Group("host", [Turn(GroupChatStates.Running, "busy", GroupChatTurnKinds.Ask)],
            Guest("codex", "codex"), Guest("busy", "gemini"), Guest("c2", "claude", display: "Claude 2")));
        await crew.ReadyAsync();
        await Until(() => crew.Bar.Items.OfType<CrewIdleSummary>().Any());

        var summary = crew.Bar.Items.OfType<CrewIdleSummary>().Single();
        await Assert.That(summary.Label).IsEqualTo("2 idle");
        await Assert.That(summary.Guests.Select(g => g.ParticipantId)).IsEquivalentTo(["codex", "c2"], CollectionOrdering.Matching);
        await Assert.That(crew.Chip("host").IsIdleGuest).IsFalse();
    });

    /// A guest's menu asks it, opens its session, makes it main or removes it; the main's only opens its session. A failed
    /// turn's actions lead its agent's menu.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_chips_menu_offers_what_its_agent_allows() => Run(async () => {
        using var crew = new Crew(Group("host", [Turn(GroupChatStates.Failed, "codex", GroupChatTurnKinds.Ask, GroupChatTurnFailureCodes.TurnFailed)],
            Guest("codex", "codex"), Guest("c2", "claude", display: "Claude 2")));
        await crew.ReadyAsync();
        await Until(() => crew.Chip("codex").HasFailed);

        await Assert.That(crew.Chip("c2").Menu.Select(m => m.Label))
            .IsEquivalentTo(["Ask Claude 2…", "Open its session", "Make Claude 2 the main…", "Remove from conversation"], CollectionOrdering.Matching);
        await Assert.That(crew.Chip("host").Menu.Select(m => m.Label)).IsEquivalentTo(["Open its session"], CollectionOrdering.Matching);
        await Assert.That(crew.Chip("codex").Menu[0].Label).IsEqualTo(GroupTurnsViewModel.RetryAction);

        crew.Chip("c2").Menu[0].Command!.Execute(null);
        await Assert.That(crew.Addressed).IsEquivalentTo(["Claude2"]);
    });

    /// Making a guest main is confirmed first, naming both changes of role.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Make_main_asks_first_and_names_both_roles() => Run(async () => {
        using var crew = new Crew(Group("host", [], Guest("codex", "codex")));
        await crew.ReadyAsync();

        crew.Chip("codex").Menu.Single(m => m.Label == "Make Codex the main…").Command!.Execute(null);

        await Assert.That(crew.Bar.Pending!.Body).IsEqualTo("Codex takes over the work in this chat and worktree. Claude Code stays as a read-only guest.");
        await crew.Rig.Client.DidNotReceiveWithAnyArgs().MakeMainAsync(default!, default!, default);

        crew.Bar.Pending.Confirm.Execute(null);
        await Until(() => crew.Rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.MakeMainAsync)));
        await Assert.That(crew.Bar.HasPending).IsFalse();
    });

    /// ⋯ changes the main or closes the conversation, the close only once confirmed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task More_changes_the_main_or_closes_once_confirmed() => Run(async () => {
        using var crew = new Crew(Group("host", [], Guest("codex", "codex")));
        crew.Rig.Client.CloseAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        await crew.ReadyAsync();

        await Assert.That(crew.Bar.MoreMenu.Select(m => m.Label))
            .IsEquivalentTo([GroupCrewBarViewModel.ChangeMainCaption, "Make Codex the main…", GroupCrewBarViewModel.CloseLabel], CollectionOrdering.Matching);

        crew.Bar.MoreMenu.Single(m => m.Label == GroupCrewBarViewModel.CloseLabel).Command!.Execute(null);
        await Assert.That(crew.Bar.Pending!.Body).IsEqualTo("The guests stop and leave. Claude Code keeps running as a normal session.");
        await crew.Rig.Client.DidNotReceiveWithAnyArgs().CloseAsync(default!, default);

        crew.Bar.Pending.Confirm.Execute(null);
        await Until(() => crew.Rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.CloseAsync)));
        await crew.Rig.Client.Received(1).CloseAsync("g1", Arg.Any<CancellationToken>());
    });

    /// A re-read that changes one agent, and the clock, leave the other chips, their menus and the bar's items in place, so
    /// an open menu or a focused chip survives them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_re_read_and_the_clock_keep_chips_and_menus_in_place() => Run(async () => {
        var (work, ask) = (Turn(GroupChatStates.Running, "host"), Turn(GroupChatStates.Waiting, "codex", GroupChatTurnKinds.Ask));
        using var crew = new Crew(Group("host", [work, ask], Guest("codex", "codex"), Guest("c2", "claude", display: "Claude 2")));
        await crew.ReadyAsync();
        await Until(() => crew.Chip("codex").StatusText == "queued #1" && crew.Bar.Items.OfType<CrewIdleSummary>().Any());
        var (hostMenu, c2Menu, idle) = (crew.Chip("host").Menu, crew.Chip("c2").Menu, crew.Bar.Items.OfType<CrewIdleSummary>().Single());
        var itemEdits = 0;
        crew.Bar.Items.CollectionChanged += (_, _) => itemEdits++;

        crew.Rig.Time.Advance(TimeSpan.FromSeconds(3));
        crew.Ticks.OnNext(System.Reactive.Unit.Default);
        await Assert.That(crew.Chip("host").StatusText).IsEqualTo("working 0:03");
        crew.Rig.Detail = Group("host", [work, ask with { State = GroupChatStates.Running }],
            Guest("codex", "codex"), Guest("c2", "claude", display: "Claude 2"));
        crew.Rig.Nudge();
        await Until(() => crew.Chip("codex").IsActive);

        await Assert.That(itemEdits).IsEqualTo(0);
        await Assert.That(crew.Bar.Items.OfType<CrewIdleSummary>().Single()).IsSameReferenceAs(idle);
        await Assert.That(crew.Chip("c2").Menu).IsSameReferenceAs(c2Menu);
        await Assert.That(crew.Chip("host").Menu).IsSameReferenceAs(hostMenu);
    });

    /// Every open turn of an agent is reachable from its chip: a queued message's Cancel beside the running one, each
    /// failed turn's Retry, and Stop while any turn runs, even behind a failure.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_chips_menu_holds_every_open_turn_of_its_agent() => Run(async () => {
        using var crew = new Crew(Group("host", [
                Turn(GroupChatStates.Running, "host"), Turn(GroupChatStates.Waiting, "host") with { RequestedAt = T0.AddSeconds(1) },
                Turn(GroupChatStates.Failed, "codex", GroupChatTurnKinds.Ask, GroupChatTurnFailureCodes.TurnFailed),
                Turn(GroupChatStates.Failed, "codex", GroupChatTurnKinds.Ask, GroupChatTurnFailureCodes.TurnFailed) with { RequestedAt = T0.AddSeconds(1) },
                Turn(GroupChatStates.Running, "codex", GroupChatTurnKinds.Ask) with { RequestedAt = T0.AddSeconds(2) },
            ], Guest("codex", "codex")));
        await crew.ReadyAsync();
        await Until(() => crew.Chip("codex").HasFailed);

        var host = crew.Chip("host").Menu.Where(m => m.IsAction).Select(m => m.Label).ToList();
        await Assert.That(host).Contains(GroupTurnsViewModel.CancelAction);
        await Assert.That(host).Contains(GroupTurnsViewModel.StopAction);
        var codex = crew.Chip("codex").Menu.Where(m => m.IsAction).Select(m => m.Label).ToList();
        await Assert.That(codex.Count(l => l == GroupTurnsViewModel.RetryAction)).IsEqualTo(2);
        await Assert.That(crew.Chip("codex").Menu.Count(m => m.IsCaption)).IsEqualTo(3);
        await Assert.That(crew.Chip("codex").ShowsStop).IsTrue();
    });

    /// A guest that left has no chip, but its open lines stay reachable under ⋯.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_left_guests_open_lines_sit_under_more() => Run(async () => {
        using var crew = new Crew(Group("host", [Turn(GroupChatStates.Failed, "gone", GroupChatTurnKinds.Ask, GroupChatTurnFailureCodes.TurnFailed)],
            Guest("gone", "gemini", GroupChatStates.Left)));
        await crew.ReadyAsync();
        await Until(() => crew.Bar.MoreMenu.Any(m => m.Label == GroupTurnsViewModel.RetryAction));

        await Assert.That(crew.Bar.Chips.Select(c => c.ParticipantId)).IsEquivalentTo(["host"]);
        await Assert.That(crew.Bar.MoreMenu[0]).IsEqualTo(CrewMenuItem.Caption("Gemini", "gone"));
    });

    /// After a close the bar stays while a turn line is left to act on, with the line under ⋯ and no chips.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_conversations_open_lines_stay_reachable() => Run(async () => {
        using var crew = new Crew(DetailWith("codex", GroupChatStates.Closed,
            Turn(GroupChatStates.Refused, "codex")));
        await crew.Rig.ReadyAsync();
        await Until(() => crew.Bar.IsShown);

        await Assert.That(crew.Bar.Chips).IsEmpty();
        await Assert.That(crew.Bar.CanInvite).IsFalse();
        await Assert.That(crew.Bar.MoreMenu.Select(m => m.Label)).Contains(GroupTurnsViewModel.ResendAction);
        await Assert.That(crew.Bar.MoreMenu.Select(m => m.Label)).DoesNotContain(GroupCrewBarViewModel.CloseLabel);
    });

    /// Once the host has left, the conversation stays with the main's session, so the close confirm names the main.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Closing_after_the_host_left_names_the_main() => Run(async () => {
        using var crew = new Crew(DetailWith("codex") with {
            Participants = [.. DetailWith("codex").Participants.Select(p => p.IsHost ? p with { State = GroupChatStates.Left } : p)],
        });
        await crew.ReadyAsync();

        crew.Bar.CloseCommand.Execute().Subscribe();

        await Assert.That(crew.Bar.Pending!.Body).IsEqualTo("The guests stop and leave. Codex keeps running as a normal session.");
    });

    /// A turn already running when the bar first reads the group counts from when it was asked for.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_turn_running_before_the_first_read_counts_from_its_request() => Run(async () => {
        using var crew = new Crew(Group("host", [Turn(GroupChatStates.Running, "host") with { RequestedAt = T0.AddSeconds(-90) }], Guest("codex", "codex")));
        await crew.ReadyAsync();
        await Until(() => crew.Chip("host").IsActive);

        await Assert.That(crew.Chip("host").StatusText).IsEqualTo("working 1:30");
    });

    /// A closed group is a normal session again: no bar.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_group_shows_no_bar() => Run(async () => {
        using var crew = new Crew(DetailWith("host", GroupChatStates.Closed));
        await crew.Rig.ReadyAsync();

        await Assert.That(crew.Bar.IsShown).IsFalse();
    });
}
