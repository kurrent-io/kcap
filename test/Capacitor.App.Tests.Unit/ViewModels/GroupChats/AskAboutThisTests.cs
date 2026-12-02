using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Remote.Models;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatInputRecipientTests;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// "Ask about this" points the next ask at a group message; a plain message to the main carries no pointer.
public class AskAboutThisTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    static readonly ParticipantMention Codex = new("codex", "Codex", "codex", ReadOnlyEnforced: false);
    static readonly Guid Question = Guid.NewGuid();
    static readonly Guid Reply = Guid.NewGuid();
    static readonly PointedMessage Pointer = new(Question, "Roman", "Why the lock?");

    static GroupChatEntryDto Message(string cursor, Guid id, DateTimeOffset at, string text, GroupChatEntryAuthorDto author) => new() {
        Cursor = cursor, Kind = GroupChatEntryKinds.Message, At = at, MessageId = id, Text = text, Author = author,
    };

    static void Seed(GroupChatRig rig) => rig.Pages.Enqueue(new() {
        Entries = [
            Message("1", Question, T0.AddSeconds(1), "Why the lock?\nIt seems redundant " + new string('x', 100),
                new() { Kind = "user", Id = "u1", Display = "Roman" }),
            Message("2", Reply, T0.AddSeconds(10), new string('y', 120),
                new() { Kind = "agent", Id = "codex", Display = "Codex 2", Vendor = "codex" }),
        ],
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Ask_about_this_points_the_next_ask_at_that_message() => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);
        var requested = 0;
        input.MentionRequested += () => requested++;

        input.PointAt(Pointer);
        await Assert.That(requested).IsEqualTo(1);
        await Assert.That(input.PointedLabel).IsEqualTo("Asking about Roman: Why the lock?");
        input.Pick(Codex, start: 0, length: 6);
        await input.SendAsync("@Codex is it needed?", [], default);

        var post = Posts(rig).Single();
        await Assert.That(post.RecipientParticipantId).IsEqualTo("codex");
        await Assert.That(post.PointedMessageId).IsEqualTo(Question);
        await Assert.That(input.Pointed).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_plain_message_drops_the_pointer() => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);

        input.PointAt(Pointer);
        await input.SendAsync("carry on", [], default);

        await Assert.That(Posts(rig).Single().PointedMessageId).IsNull();
        await Assert.That(input.Pointed).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Clearing_the_pointer_leaves_the_recipient() => Run(async () => {
        using var rig = new GroupChatRig();
        using var input = await Grouped(rig);
        input.PointAt(Pointer);
        input.Pick(Codex, start: 0, length: 6);

        input.ClearPointer();

        await Assert.That(input.Pointed).IsNull();
        await Assert.That(input.PointedMessageId).IsNull();
        await Assert.That(input.Recipient).IsNotNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_row_points_at_the_latest_group_message_at_or_before_it() => Run(async () => {
        using var rig = new GroupChatRig();
        Seed(rig);
        using var input = await Grouped(rig);

        var reply = input.PointerAt(GroupFeedOffsets.After(0, T0.AddSeconds(5)));
        await Assert.That(reply).IsEqualTo(new PointedMessage(Question, "Roman", "Why the lock?"));
        await Assert.That(input.PointerAt(GroupFeedOffsets.After(0, T0.AddSeconds(1)))!.MessageId).IsEqualTo(Question);

        var answer = input.PointerAt(GroupFeedOffsets.After(0, T0.AddSeconds(10)))!;
        await Assert.That(answer.MessageId).IsEqualTo(Reply);
        await Assert.That(answer.AuthorDisplay).IsEqualTo("Codex 2");
        await Assert.That(answer.Excerpt.Length).IsEqualTo(80);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Nothing_is_offered_before_the_group_or_without_a_guest_to_ask() => Run(async () => {
        using var rig = new GroupChatRig();
        Seed(rig);
        using var input = await Grouped(rig);

        await Assert.That(input.PointerAt(2)).IsNull();
        await Assert.That(input.CanAskAbout(GroupFeedOffsets.After(0, T0.AddSeconds(5)))).IsTrue();

        rig.Detail = DetailWith("host") with { Participants = [DetailWith("host").Participants[0]] };
        rig.Nudge();
        await Until(() => !input.CanAskAbout(GroupFeedOffsets.After(0, T0.AddSeconds(5))));
    });
}
