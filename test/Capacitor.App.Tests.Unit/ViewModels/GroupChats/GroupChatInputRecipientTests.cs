using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// An ask goes to the guest picked with @ or named by a typed @ opening the text, and an edit that drops the pick says where
/// the message goes instead; the main and a left or failed participant are never offered.
public class GroupChatInputRecipientTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    static readonly ParticipantMention Codex = new("codex", "Codex", "codex", ReadOnlyEnforced: false);

    internal static async Task<GroupChatInput> Grouped(GroupChatRig rig, IObservable<IReadOnlyDictionary<string, string[]>?>? capabilities = null) {
        var own = new ServerChatInput("a1", rig.Lane, Observable.Return(SessionAccessState.Established),
            new BehaviorSubject<ChatSessionInfo>(new("Running", "Running", "claude", null, null, null, false, "", "s-host")), hasTerminal: true);
        var input = new GroupChatInput(own, rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, capabilities);
        await rig.ReadyAsync();
        return input;
    }

    internal static List<PostGroupChatMessageRequestDto> Posts(GroupChatRig rig) =>
        [.. rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync))
            .Select(c => (PostGroupChatMessageRequestDto)c.GetArguments()[1]!)];

    static GroupChatDetailDto WithLeftGuest(string main) {
        var detail = DetailWith(main);
        return detail with {
            Participants = [.. detail.Participants,
                new() { ParticipantId = "gone", Vendor = "gemini", Model = "pro", State = GroupChatStates.Left },
                new() { ParticipantId = "broken", Vendor = "cursor", Model = "", State = GroupChatStates.Failed }],
        };
    }

    /// A guest whose join failed has no session to ask, so it is not offered either.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_main_and_a_left_or_failed_participant_are_never_offered() => Run(async () => {
        using var rig = new GroupChatRig { Detail = WithLeftGuest("host") };
        using var input = await Grouped(rig);

        await Assert.That(input.Participants.Rows("@", 1)!.Cast<ParticipantMention>().Select(p => p.ParticipantId))
            .IsEquivalentTo(["codex"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_host_is_offered_once_another_agent_is_main() => Run(async () => {
        using var rig = new GroupChatRig { Detail = WithLeftGuest("codex") };
        using var input = await Grouped(rig);

        await Assert.That(input.Participants.Rows("@", 1)!.Cast<ParticipantMention>().Select(p => p.Display))
            .IsEquivalentTo(["Claude Code"], CollectionOrdering.Matching);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_guest_is_read_only_where_its_vendor_enforces_it() => Run(async () => {
        using var rig = new GroupChatRig();
        var capabilities = Observable.Return<IReadOnlyDictionary<string, string[]>?>(
            new Dictionary<string, string[]> { ["codex"] = [HostedVendorCapabilities.AskReadOnly] });
        using var input = await Grouped(rig, capabilities);

        await Assert.That(input.Participants.Rows("@", 1)!.Cast<ParticipantMention>().Single().ReadOnlyEnforced).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_picked_guest_is_the_recipient_until_its_token_is_edited() => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);

        input.Pick(Codex, start: 0, length: 6);
        input.TrackEdit("@Codex what now?");
        await Assert.That(input.Recipient!.Display).IsEqualTo("Codex");
        await Assert.That(input.RecipientLabel).IsEqualTo("Asking Codex");
        await Assert.That(input.Hint).IsEqualTo("Enter asks Codex · Shift+Enter for a new line");

        input.TrackEdit("@Code what now?");
        await Assert.That(input.Recipient).IsNull();
        await Assert.That(input.RecipientLabel).IsEqualTo("Sends to Claude Code");

        input.TrackEdit("");
        await Assert.That(input.RecipientLabel).IsNull();
    });

    /// Two guests of one vendor go by the names the group gives them, offered and typed alike.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Two_guests_of_one_vendor_are_offered_and_addressed_by_their_group_names() => Run(async () => {
        var detail = DetailWith("host");
        using var rig = new GroupChatRig {
            Detail = detail with {
                Participants = [.. detail.Participants.Select(p => p.ParticipantId == "codex" ? p with { Display = "Codex" } : p),
                    new() { ParticipantId = "codex2", Vendor = "codex", Model = "gpt-5", State = GroupChatStates.Live, AgentId = "a3", Display = "Codex 2" }],
            },
        };
        using var input = await Grouped(rig);

        await Assert.That(input.Participants.Rows("@", 1)!.Cast<ParticipantMention>().Select(p => p.Display))
            .IsEquivalentTo(["Codex", "Codex 2"], CollectionOrdering.Matching);

        await Assert.That(await input.SendAsync("@Codex2 is this right?", [], default)).IsEqualTo(ChatSendOutcome.Accepted);
        await Assert.That(Posts(rig).Single().RecipientParticipantId).IsEqualTo("codex2");
    });

    /// A typed handle is one whole token matched exactly: a guest that left takes its handle with it, and no shorter name
    /// stands in for it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("@Codex2 hello")]
    [Arguments("@Codex 2 hello")]
    public Task A_handle_of_a_guest_that_left_addresses_nobody(string text) => Run(async () => {
        var detail = DetailWith("host");
        using var rig = new GroupChatRig {
            Detail = detail with {
                Participants = [.. detail.Participants.Where(p => p.ParticipantId != "codex"),
                    new() { ParticipantId = "codex2", Vendor = "codex", Model = "gpt-5", State = GroupChatStates.Left, Display = "Codex 2" }],
            },
        };
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync(text, [], default)).IsEqualTo(ChatSendOutcome.Accepted);

        await Assert.That(Posts(rig).Single().RecipientParticipantId).IsNull();
    });

    /// A guest in the picker shows its model and effort beside its name; an unknown model, an empty effort and the
    /// "default" effort show nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("gpt-5", "high", "gpt-5 · high")]
    [Arguments("gpt-5", "default", "gpt-5")]
    [Arguments("gpt-5", null, "gpt-5")]
    [Arguments("", "high", "high")]
    [Arguments("", null, null)]
    public Task A_guest_is_offered_with_its_model_and_effort(string model, string? effort, string? expected) => Run(async () => {
        var detail = DetailWith("host");
        using var rig = new GroupChatRig {
            Detail = detail with {
                Participants = [.. detail.Participants.Select(p => p.ParticipantId == "codex" ? p with { Model = model, Effort = effort } : p)],
            },
        };
        using var input = await Grouped(rig);

        await Assert.That(input.Participants.Rows("@", 1)!.Cast<ParticipantMention>().Single().Detail).IsEqualTo(expected);
    });

    /// A text opening with a guest's name typed after @, by label or vendor id in any case, asks that guest as a pick would;
    /// the main's name, a name inside a longer word, a name later in the text or one nobody has sends to the main.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("@Codex is this right?", "codex")]
    [Arguments("@codex is this right?", "codex")]
    [Arguments("  @CODEX, is this right?", "codex")]
    [Arguments("@Claude Code is this right?", null)]
    [Arguments("@claude is this right?", null)]
    [Arguments("@ClaudeCode is this right?", null)]
    [Arguments("@Codex: is this right?", "codex")]
    [Arguments("@Codexy is this right?", null)]
    [Arguments("so @Codex is this right?", null)]
    [Arguments("@Gemini is this right?", null)]
    public Task A_typed_name_at_the_start_is_resolved_at_send(string text, string? recipient) => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync(text, [], default)).IsEqualTo(ChatSendOutcome.Accepted);

        var post = Posts(rig).Single();
        await Assert.That(post.RecipientParticipantId).IsEqualTo(recipient);
        await Assert.That(post.Text).IsEqualTo(text);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Sending_after_a_pick_asks_that_guest_and_keeps_the_name_in_the_text() => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);
        input.Pick(Codex, start: 0, length: 6);

        await Assert.That(await input.SendAsync("@Codex is this right?", [], default)).IsEqualTo(ChatSendOutcome.Accepted);

        var post = Posts(rig).Single();
        await Assert.That(post.RecipientParticipantId).IsEqualTo("codex");
        await Assert.That(post.Text).IsEqualTo("@Codex is this right?");
        await Assert.That(input.Recipient).IsNull();
    });

    /// A refused question says why in terms of the guest it was for.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatRefusalCodes.RecipientIsMain, "Codex is the main agent now. Remove @Codex and send again.")]
    [Arguments(GroupChatRefusalCodes.AsksUnavailable, "Codex has left this conversation. Ask another agent.")]
    [Arguments(GroupChatRefusalCodes.PointedMessageUnknown, "The message you asked about isn't in this conversation. Clear it and ask again.")]
    public Task A_refused_ask_says_why(string code, string expected) => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, code)));
        using var input = await Grouped(rig);
        input.Pick(Codex, start: 0, length: 6);

        await Assert.That(await input.SendAsync("@Codex is this right?", [], default)).IsEqualTo(ChatSendOutcome.Rejected);

        await Assert.That(input.Hint).IsEqualTo(expected);
    });
}
