using System.Collections.Frozen;
using System.Reactive.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.App.Views;
using Capacitor.Cli.Core;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using DynamicData;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.RemoteFixtures;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// Both session workspaces follow the group their session hosts through one seam, and stay as they were outside one.
public class GroupChatWorkspaceTests {
    /// A group chat rig behind a remote host on the same lane, a daemon listed with a shared worktree, and per-session events.
    sealed class Rig : IDisposable {
        public readonly GroupChatRig Group;
        public readonly RemoteHost Host;
        public readonly FakeRemoteAgents RemoteAgents = new();
        public readonly Dictionary<string, SessionEventDto[]> Events = new(StringComparer.Ordinal);
        public readonly GroupChatServices Services;

        public Rig(string? listedGroup = "g1") {
            Group = new GroupChatRig(listedGroup);
            Host = new RemoteHost(Group.Lane, Group.Directory);
            RemoteAgents.DaemonsSubject.OnNext([new DaemonInfo {
                Name = "mac-mini", SupportedVendors = ["claude", "codex"], Capabilities = [DaemonCapabilities.SharedWorkspace],
            }]);
            Services = new GroupChatServices(Group.Client, Group.Lane, new GroupChatAvailability(Group.Launch, Group.Lane), Group.Directory,
                Host.Access, ReadEvents, RemoteAgents,
                Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty));
        }

        public SessionEventsReader ReadEvents => FakeSessionEvents.Paged((sessionId, _) => Task.FromResult(new SessionDetailFetch(
            new SessionDetailDto {
                SessionId = sessionId, Events = Events.GetValueOrDefault(sessionId) ?? [],
                LastEventNumber = Events.GetValueOrDefault(sessionId) is { Length: > 0 } events ? events[^1].EventNumber : -1,
            })));

        public RemoteSessionViewModel Remote(AgentRow row) => Host.New(row, Services, ReadEvents, Group.Time);

        /// Polls the condition, letting the chat read its feed between checks.
        public async Task UntilAsync(Func<bool> condition, string what) {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition()) {
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
                Group.Time.Advance(ChatTabViewModel.PollInterval);
                await Task.Delay(10);
            }
        }

        public void Dispose() {
            Group.Dispose();
            Host.Dispose();
            RemoteAgents.Dispose();
        }
    }

    static int PostsTo(GroupChatRig rig, string text) => rig.Client.ReceivedCalls()
        .Count(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync) && c.GetArguments()[1] is PostGroupChatMessageRequestDto { Text: var sent } && sent == text);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_session_outside_a_group_keeps_its_own_feed_and_input() => RunOnUiAsync(async () => {
        using var rig = new Rig(listedGroup: null);
        rig.Group.Connect();
        var vm = rig.Remote(rig.Group.Row.Value);
        try {
            await rig.UntilAsync(() => vm.Chat.ShowsComposer && vm.Chat.ComposerHint.StartsWith("Enter sends", StringComparison.Ordinal), "the composer");

            vm.Chat.ComposerText = "do it";
            await vm.Chat.SendCommand.Execute();

            await Assert.That(rig.Group.Lane.UserInputs).Contains(("a1", "do it"));
            await Assert.That(PostsTo(rig.Group, "do it")).IsEqualTo(0);
            await Assert.That(rig.Group.Lane.ChatSubscribes).IsEquivalentTo(["s-host"]);
            await Assert.That(rig.Group.Lane.GroupChatSubscribes).IsEmpty();
            await Assert.That(vm.WorkContext.Participants!.IsGroup).IsFalse();
        } finally { await vm.TeardownAsync(); }
    });

    /// The host's reply after the group's cutoff is the group's, so only there does it carry a header naming its agent.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("g1", true)]
    [Arguments(null, false)]
    public Task Only_a_group_chat_names_the_agent_above_its_reply(string? group, bool named) => RunOnUiAsync(async () => {
        using var rig = new Rig(listedGroup: group);
        rig.Events["s-host"] = [
            Event(0, CanonicalEventTypes.UserMessageReceived, Hello), Event(1, CanonicalEventTypes.AssistantTextGenerated, HiThere),
            Event(2, CanonicalEventTypes.AssistantTextGenerated, """{"content":"settled"}"""),
            Event(3, CanonicalEventTypes.UserMessageReceived, """{"content":"go on"}"""),
            Event(4, CanonicalEventTypes.AssistantTextGenerated, """{"content":"on it"}"""),
        ];
        rig.Group.Connect();
        var vm = rig.Remote(rig.Group.Row.Value);
        var window = new Window { Content = new ChatTabView { DataContext = vm.Chat }, Width = 800, Height = 600 };
        try {
            window.Show();
            await rig.UntilAsync(() => vm.Chat.Items.OfType<AssistantTextItem>().Any(i => i.Text == "on it"), "the reply");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = window.GetVisualDescendants().OfType<Control>().Select(AutomationProperties.GetName).ToList();
            await Assert.That(names.Contains("Reply from Claude Code")).IsEqualTo(named);
            await Assert.That(vm.Chat.Items.OfType<ReplyAuthorItem>().Count()).IsEqualTo(named ? 1 : 0);
        } finally {
            window.Close();
            await vm.TeardownAsync();
        }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_hosting_session_reads_the_group_feed_and_sends_to_the_group() => RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Group.Connect();
        var vm = rig.Remote(rig.Group.Row.Value);
        try {
            await rig.UntilAsync(() => rig.Group.Lane.ChatSubscribes.Contains("s-codex"), "the guest's session in the group feed");
            await rig.UntilAsync(() => vm.Chat.HasSeed && vm.Chat.ComposerHint.StartsWith("Enter sends to Claude Code", StringComparison.Ordinal),
                "the group composer");

            vm.Chat.ComposerText = "go on";
            await vm.Chat.SendCommand.Execute();

            await rig.UntilAsync(() => PostsTo(rig.Group, "go on") == 1, "the group post");
            await Assert.That(rig.Group.Lane.UserInputs).IsEmpty();
            await Assert.That(vm.WorkContext.Participants!.Rows.Select(r => r.Label))
                .IsEquivalentTo(["Claude Code · opus", "Codex · gpt-5"], CollectionOrdering.Matching);
            await Assert.That(vm.Chat.GroupTurns).IsNotNull();
            await Assert.That(vm.Chat.ContinueWith!.IsOffered).IsTrue();
        } finally { await vm.TeardownAsync(); }
        await rig.UntilAsync(() => rig.Group.Lane.GroupChatUnsubscribes.Contains("g1"), "the group released with the workspace");
    });

    /// Once the host has left, the main keeps the conversation: its own chat follows the group, and what is sent from it
    /// goes to the group, so to the new main.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task After_the_host_left_the_mains_chat_sends_to_the_group() => RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Group.Detail = DetailWith("codex") with {
            Participants = [.. DetailWith("codex").Participants.Select(p => p.IsHost ? p with { State = GroupChatStates.Left } : p)],
        };
        var main = GuestRow("a2", "codex") with { GroupChat = new() { GroupId = "g1", Role = GroupChatRoles.Participant, IsMain = true } };
        rig.Group.Connect();
        var vm = rig.Remote(main);
        try {
            await rig.UntilAsync(() => vm.Chat.HasSeed && vm.Chat.ComposerHint.StartsWith("Enter sends to Codex", StringComparison.Ordinal),
                "the group composer on the main's chat");

            vm.Chat.ComposerText = "carry on";
            await vm.Chat.SendCommand.Execute();

            await rig.UntilAsync(() => PostsTo(rig.Group, "carry on") == 1, "the group post");
            await Assert.That(rig.Group.Lane.UserInputs).IsEmpty();
        } finally { await vm.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continue_with_keeps_the_same_tab_and_its_rows() => RunOnUiAsync(async () => {
        using var rig = new Rig(listedGroup: null);
        rig.Events["s-host"] = [Event(0, CanonicalEventTypes.UserMessageReceived, Hello), Event(1, CanonicalEventTypes.AssistantTextGenerated, HiThere)];
        rig.Group.Client.CreateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(Written("codex")));
        rig.Group.Detail = DetailWith("codex");
        rig.Group.Pages.Enqueue(new() { Entries = [new() {
            Cursor = "1", Kind = GroupChatEntryKinds.MainChanged, At = DateTimeOffset.UtcNow.AddMinutes(1), ParticipantId = "codex",
        }] });
        rig.Group.Connect();
        var vm = rig.Remote(rig.Group.Row.Value);
        try {
            var chat = vm.Chat;
            await rig.UntilAsync(() => chat.Items.Count == 2, "the session's rows");
            var before = chat.Items.Select(i => i.GetType()).ToList();
            await rig.UntilAsync(() => chat.ContinueWith is { CanContinue: true, SelectedVendor: "codex" }, "the offer");

            chat.ContinueWith!.Opened();
            await chat.ContinueWith.ContinueCommand.Execute();
            rig.Group.Nudge();

            await rig.UntilAsync(() => chat.Items.Count == 3, "the divider");
            await Assert.That(vm.Chat).IsSameReferenceAs(chat);
            await Assert.That(chat.Items.Take(2).Select(i => i.GetType())).IsEquivalentTo(before, CollectionOrdering.Matching);
            await Assert.That(chat.Items[^1]).IsTypeOf<MainSwitchItem>();
            await rig.Group.Client.Received(1).MakeMainAsync("g1", "codex", Arg.Any<CancellationToken>());
            await Assert.That(rig.Group.Lane.GroupChatSubscribes).IsEquivalentTo(["g1"]);
        } finally { await vm.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_local_workspace_follows_its_group_too() => RunOnUiAsync(async () => {
        using var rig = new Rig();
        rig.Group.Directory.Rows.AddOrUpdate(rig.Group.Row.Value with { Key = "local:a1", Origin = AgentOrigin.Local });
        var daemon = new FakeDaemonClientService();
        daemon.SnapshotsSubject.OnNext(FakeDaemonClientService.Snap(daemon: "mac-mini", supportedVendors: ["claude", "codex"]));
        var vm = new WorkspaceViewModel("a1", daemon, WorkspaceFixtures.NewActions(), new FakeTerminalAttachClientFactory().Factory,
            () => new FakeTerminalSurface(), rig.Group.Time, new RecordingOpener(), new FakePermissionService(), new FakeWorkContextSource(),
            new ScriptedLocalControlOps(), new NoAttachmentUploader(), directory: rig.Group.Directory, groupChat: rig.Services);
        try {
            daemon.Agents.AddOrUpdate(WorkspaceFixtures.Agent("a1", "claude", hasTerminal: true, sessionId: "s-host") with {
                TranscriptPath = "/nowhere/s-host.jsonl",
            });
            rig.Group.Connect();
            await rig.UntilAsync(() => rig.Group.Lane.ChatSubscribes.Contains("s-codex"), "the guest's session in the group feed");
            await rig.UntilAsync(() => vm.Chat?.ComposerHint.StartsWith("Enter sends to Claude Code", StringComparison.Ordinal) == true,
                "the group composer");

            vm.Chat!.ComposerText = "go on";
            await vm.Chat.SendCommand.Execute();
            await vm.WorkContext.Participants!.Rows[1].OpenSessionCommand.Execute("s-codex");

            await Assert.That(PostsTo(rig.Group, "go on")).IsEqualTo(1);
            await Assert.That(vm.Chat.ContinueWith!.IsOffered).IsTrue();
            await Assert.That(vm.Chat.GroupTurns).IsNotNull();
            await Assert.That(vm.LinkedSession!.Chat.ReadOnlyNotice).IsEqualTo(LinkedSessionPaneViewModel.Notice);
            await Assert.That(vm.ShowsChat).IsFalse();
        } finally { await vm.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_server_only_row_shows_the_group_but_offers_no_continue() => RunOnUiAsync(async () => {
        using var rig = new Rig();
        var row = RemoteHost.ServerRow("s-host") with { GroupChat = new() { GroupId = "g1", Role = GroupChatRoles.Host, IsMain = true } };
        rig.Group.Connect();
        var vm = rig.Remote(row);
        try {
            await rig.UntilAsync(() => rig.Group.Lane.ChatSubscribes.Contains("s-codex"), "the guest's session in the group feed");
            await rig.UntilAsync(() => vm.WorkContext.Participants!.IsGroup, "the participants");

            await Assert.That(vm.Chat.ContinueWith).IsNull();
            await Assert.That(vm.Chat.ShowsComposer).IsFalse();
            await Assert.That(vm.Chat.CanSendText).IsFalse();
        } finally { await vm.TeardownAsync(); }
    });
}
