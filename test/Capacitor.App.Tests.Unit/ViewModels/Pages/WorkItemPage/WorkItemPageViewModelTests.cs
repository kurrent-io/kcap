using System.Reactive.Linq;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Pages.WorkItemPage;
using Capacitor.Remote.Models;
using Lucide.Avalonia;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels.Pages.WorkItemPage;

public class WorkItemPageViewModelTests {
    static WorkItemPageViewModel Page(FakeWorkItemPageApi api, FakeAgentDirectory directory) =>
        new("w1", api, directory, TimeProvider.System, new HashSet<string>());

    /// The title and goal edit in place: an unchanged one sends nothing, a blank goal clears it, and the header shows
    /// the saved text at once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_title_and_goal_save_in_place_and_a_blank_goal_clears_it() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi();
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await page.TitleEditor.BeginEditCommand.Execute();
        await Assert.That(page.TitleEditor.Draft).IsEqualTo("Checkout");
        page.TitleEditor.Draft = " Checkout ";
        await page.TitleEditor.SaveCommand.Execute();
        await page.GoalEditor.BeginEditCommand.Execute();
        await Assert.That(page.GoalEditor.Draft).IsEqualTo("Pay in two steps");
        page.GoalEditor.Draft = " ";
        await page.GoalEditor.SaveCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["goal <none>"]);
        await Assert.That(page.Goal).IsNull();
        await Assert.That(page.GoalEditor.IsEditing).IsFalse();

        await page.TitleEditor.BeginEditCommand.Execute();
        page.TitleEditor.Draft = "One-step checkout";
        await page.TitleEditor.SaveCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["goal <none>", "title One-step checkout"]);
        await Assert.That(page.Title).IsEqualTo("One-step checkout");
    });

    /// A refused save keeps the field open for another try and the page says what failed.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refused_save_keeps_the_field_open() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Accepts = false };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await page.GoalEditor.BeginEditCommand.Execute();
        page.GoalEditor.Draft = "Pay in one step";
        await page.GoalEditor.SaveCommand.Execute();

        await Assert.That(page.GoalEditor.IsEditing).IsTrue();
        await Assert.That(page.Goal).IsEqualTo("Pay in two steps");
        await Assert.That(page.Message).IsNotNull();
    });

    /// Without slices the page offers to add one until the field for it opens, and what is on the work item itself
    /// stays apart from the slices, so both layouts can show it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_work_item_without_slices_says_so_and_keeps_its_loose_ends() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi {
            Status = "in_review", Parts = [], Sessions = [.. FakeWorkItemPageApi.In(null, "s1")],
            LooseEnds = [new() { LooseEndId = "l1", Text = "Rename the page" }],
        };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await Assert.That(page.StatusLabel).IsEqualTo("In review");
        await Assert.That((page.HasSlices, page.ShowsNoSlices)).IsEqualTo((false, true));
        await Assert.That((page.LooseEnds?.Count, page.OtherSessions?.Count)).IsEqualTo((1, 1));

        await page.ComposeCommand.Execute(WorkStatus.Open);
        await Assert.That(page.ShowsNoSlices).IsFalse();
        await Assert.That(page.StatusGroups).HasSingleItem();

        page.CloseComposer();
        await Assert.That(page.ShowsNoSlices).IsTrue();
    });

    /// Resources lists the work item's own links and its slices' links once each, a slice's link naming its slice.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Resources_roll_up_each_slices_links_once() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var issue = new WorkItemLinkDto { Kind = "issue", ShortKey = "WI-1", Url = "https://linear.app/i/WI-1" };
        var pr    = new WorkItemLinkDto { Kind = "pr", ShortKey = "!12", Url = "https://github.com/o/r/pull/12" };
        var api = new FakeWorkItemPageApi {
            Links = [issue],
            Parts = [FakeWorkItemPageApi.Part("p1", "open") with { Links = [pr, issue] }]
        };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await Assert.That(page.Links.Select(link => (link.DisplayKey, link.PartTitle)))
            .IsEquivalentTo([("WI-1", (string?)null), ("PR#12", "Card form")], CollectionOrdering.Matching);
    });

    /// An opened loose end stays open when the page is read again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_opened_loose_end_stays_open_when_the_page_is_read_again() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { LooseEnds = [new() { LooseEndId = "l1", Text = "remove the copy" }, new() { LooseEndId = "l2", Text = "rename the page" }] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        IEnumerable<bool> Opened() => ((WorkItemPageLooseEndsGroup)page.LooseEnds!).LooseEnds.Select(looseEnd => looseEnd.IsExpanded);

        await ((WorkItemPageLooseEndsGroup)page.LooseEnds!).LooseEnds[1].ToggleCommand.Execute();
        await page.ComposeCommand.Execute(WorkStatus.Open);

        await Assert.That(Opened()).IsEquivalentTo([false, true], CollectionOrdering.Matching);
    });

    /// A long list of resources shows a few until it is expanded, what is still open first, and stays expanded when the
    /// page is read again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Long_resources_show_the_open_ones_first_until_expanded() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        static WorkItemLinkDto Pr(int number, string state) => new() { Kind = "pr", ShortKey = $"!{number}", State = state, Url = $"https://github.com/o/r/pull/{number}" };
        var api = new FakeWorkItemPageApi { Links = [Pr(1, "merged"), Pr(2, "closed"), Pr(3, "open"), Pr(4, "merged"), Pr(5, "open")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await Assert.That(page.ShownLinks.Visible.Select(link => link.DisplayKey)).IsEquivalentTo(["PR#3", "PR#5", "PR#1"], CollectionOrdering.Matching);
        await Assert.That(page.ShownLinks.ToggleLabel).IsEqualTo("Show 2 more");

        await page.ShownLinks.ToggleCommand.Execute();
        page.HoldRebuilds(true);
        await page.ComposeCommand.Execute(WorkStatus.Open);
        page.HoldRebuilds(false);

        await Assert.That(page.ShownLinks.Visible).Count().IsEqualTo(5);
    });

    static WorkItemPartDetailDto Waiting(string id, params string[] on) =>
        FakeWorkItemPageApi.Part(id, "open") with { WaitsOn = [.. on.Select(other => new WorkItemRefDto { WorkItemId = other, Title = other })] };

    /// A wait shows on the slice at once, before any read reports it, and a refused one is put back with a message.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_wait_shows_at_once_and_a_refused_one_is_put_back() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("a", "open"), FakeWorkItemPageApi.Part("b", "open")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        WorkItemPagePart B() => OnlyGroup(page).Parts.Single(part => part.Id == "b");

        await B().BlockerPicker.Options.Single().ToggleCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["wait b on a"]);
        await Assert.That(B().Blockers).IsNotEmpty();

        await B().BlockerPicker.Options.Single().ToggleCommand.Execute();
        await Assert.That(api.Calls.Last()).IsEqualTo("stop waiting b on a");
        await Assert.That(B().Blockers).IsEmpty();

        api.Accepts = false;
        var refused = B().BlockerPicker.Options.Single();
        await refused.ToggleCommand.Execute();

        await Assert.That((refused.IsSelected, B().Blockers.Count)).IsEqualTo((false, 0));
        await Assert.That(page.Message).IsNotNull();
    });

    /// A slice can't be made to wait on one that waits on it, directly or through others: its choice is off, and in the
    /// graph it can't be dropped there, while a drop that makes no loop asks first and then records the wait.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_wait_that_would_loop_is_not_offered() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [Waiting("a"), Waiting("b", "a"), Waiting("c", "b")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        var parts = OnlyGroup(page).Parts.ToDictionary(part => part.Id);
        await page.ShowTreeCommand.Execute();

        await Assert.That(parts["a"].BlockerPicker.Options.Select(option => (option.Id, option.WouldCreateCycle))).IsEquivalentTo([("b", true), ("c", true)]);
        await Assert.That(await parts["a"].BlockerPicker.Options[0].ToggleCommand.CanExecute.FirstAsync()).IsFalse();
        await Assert.That(page.DropOn(parts["a"], parts["c"]) is null).IsTrue();
        await Assert.That(page.DropOn(parts["c"], parts["b"]) == WorkItemPageViewModel.Stay).IsTrue();

        page.DropOn(parts["c"], parts["a"])!();
        await Assert.That(page.DropPrompt).IsNotNull();
        await page.ConfirmDropCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["wait c on a"]);
    });

    /// The tree nests each slice under the slice it waits on that finishes last, naming its other waits on the row, and
    /// the viewer's choice of it outlasts the page.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_tree_nests_slices_under_what_they_wait_on() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [Waiting("c", "a", "b"), Waiting("d"), Waiting("b", "a"), Waiting("a")] };
        var flipped = new HashSet<string>();
        using var directory = new FakeAgentDirectory();
        using var page = new WorkItemPageViewModel("w1", api, directory, TimeProvider.System, flipped);

        await Assert.That(page.Tree.Rows.Select(row => (row.Item.Id, row.Depth, string.Join(",", row.AdditionalBlockerTitles))))
            .IsEquivalentTo([("d", 0, ""), ("a", 0, ""), ("b", 1, ""), ("c", 2, "a")], CollectionOrdering.Matching);

        await page.ShowTreeCommand.Execute();
        using var reopened = new WorkItemPageViewModel("w1", api, directory, TimeProvider.System, flipped);
        await Assert.That((reopened.IsTree, reopened.IsList)).IsEqualTo((true, false));

        await reopened.ShowListCommand.Execute();
        using var again = new WorkItemPageViewModel("w1", api, directory, TimeProvider.System, flipped);
        await Assert.That((again.IsTree, again.IsList)).IsEqualTo((false, true));
    });

    /// A slice moves to its new status group as soon as the change is recorded, though the read that follows still
    /// reports the old status (this fake never catches up), and goes back to the read's status when the viewer hands
    /// it back to its links.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_set_status_moves_the_slice_before_the_read_model_has_it() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi();
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await OnlyGroup(page).Parts.Single().SetStatusCommand.Execute("in_review");

        await Assert.That(api.Calls).IsEquivalentTo(["status p1 in_review"]);
        await Assert.That(OnlyGroup(page).Status).IsEqualTo(WorkStatus.InReview);

        await OnlyGroup(page).Parts.Single().SetStatusCommand.Execute("");

        await Assert.That(OnlyGroup(page).Status).IsEqualTo(WorkStatus.InProgress);
    });

    /// A session dropped on a status's group becomes a new slice named after it, holding it, in that status.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_session_dropped_on_a_status_becomes_a_slice_there() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Sessions = [FakeWorkItemPageApi.Session("s9")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        var session = page.Groups.OfType<WorkItemPageOtherSessionsGroup>().Single().Sessions.Single();

        page.DropOn(session, page.Groups.OfType<WorkItemPageStatusGroup>().Single())!();
        await page.ConfirmDropCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["add Spike the card form", "move s9 to p9", "status p9 in_progress"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });

    /// A slice is added in the status whose group the field was opened in, even one with no slices yet, and the field
    /// stays open for the next one. Opening the field already open keeps the groups, so it isn't redrawn.
    /// Open is never set, so links still decide a slice added there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Adding_a_slice_from_the_tree_opens_the_list_that_holds_its_field() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var directory = new FakeAgentDirectory();
        using var page = Page(new FakeWorkItemPageApi(), directory);
        await page.ShowTreeCommand.Execute();

        await page.ComposeCommand.Execute(WorkStatus.Open);

        await Assert.That(page.IsList).IsTrue();
        await Assert.That(page.Composing).IsEqualTo(WorkStatus.Open);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_slice_is_added_in_the_status_it_was_typed_into() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi();
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        await page.ComposeCommand.Execute(WorkStatus.InReview);
        await Assert.That(page.Groups.OfType<WorkItemPageStatusGroup>().Single(group => group.Status == WorkStatus.InReview).IsComposing).IsTrue();
        var groups = page.Groups;
        await page.ComposeCommand.Execute(WorkStatus.InReview);
        await Assert.That(page.Groups).IsSameReferenceAs(groups);
        page.NewPartTitle = " Review copy ";
        await page.AddPartCommand.Execute();
        await page.ComposeCommand.Execute(WorkStatus.Open);
        page.NewPartTitle = "Polish";
        await page.AddPartCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["add Review copy", "status p9 in_review", "add Polish"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((page.Composing, page.NewPartTitle)).IsEqualTo((WorkStatus.Open, ""));

        page.CloseComposer();
        await Assert.That(page.Groups.Any(group => group is WorkItemPageStatusGroup { IsComposing: true })).IsFalse();
    });

    /// A slice dropped on the other sessions moves each of its sessions there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_slice_dropped_on_the_other_sessions_hands_them_its_sessions() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("p1", "open")], Sessions = [.. FakeWorkItemPageApi.In("p1", "s1", "s2"), .. FakeWorkItemPageApi.In(null, "s3")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        page.DropOn(((WorkItemPageStatusGroup)page.Groups[0]).Parts.Single(), page.Groups.OfType<WorkItemPageOtherSessionsGroup>().Single())!();
        await page.ConfirmDropCommand.Execute();

        await Assert.That(api.Calls).IsEquivalentTo(["move s1 to w1", "move s2 to w1"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });

    static WorkItemPageStatusGroup OnlyGroup(WorkItemPageViewModel page) => (WorkItemPageStatusGroup)page.Groups.Single();

    static string[] Ids(WorkItemPageStatusGroup group) => [.. group.Parts.Select(part => part.Id)];

    static void Run(WorkItemPageViewModel page, WorkItemPagePart part, LucideIconKind icon) => page.CreateMenu(part, _ => { }).Single(item => item.Icon == icon).Run();

    /// A slice's menu groups arranging, statuses and delete under dividers, and offers no Start session on a page that
    /// can't launch one, without leaving a divider in its place.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_slice_menu_divides_its_groups_and_offers_start_only_where_sessions_launch() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "open")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        var menu = page.CreateMenu(OnlyGroup(page).Parts[0], _ => { });

        await Assert.That(menu.Select(item => item.Icon)).DoesNotContain(LucideIconKind.Play);
        await Assert.That(menu.Count(item => item.StartsGroup)).IsEqualTo(2);
        await Assert.That(menu[0].StartsGroup).IsFalse();
    });

    /// A slice moved down takes its place at once and keeps it, though the read that follows still reports the old
    /// order (this fake never catches up).
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_moved_slice_keeps_its_new_place_before_the_read_model_has_it() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "open"), FakeWorkItemPageApi.Part("p3", "open")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        Run(page, OnlyGroup(page).Parts[0], LucideIconKind.ArrowDown);

        await Assert.That(api.Calls).IsEquivalentTo(["order p2,p1,p3"]);
        await Assert.That(Ids(OnlyGroup(page))).IsEquivalentTo(["p2", "p1", "p3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });

    /// A session dropped on another slice shows there at once, among its sessions newest first as the server lists
    /// them, and stays though the read that follows still reports it where it was (this fake never catches up); a
    /// refused move puts it back.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public Task A_dropped_session_shows_where_it_landed_until_refused(bool accepted) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        static WorkItemSessionDto Active(string id, string partId, int day) =>
            FakeWorkItemPageApi.Session(id, partId) with { LastActivityAt = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero) };
        var api = new FakeWorkItemPageApi {
            Accepts = accepted, Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "open")],
            Sessions = [Active("s1", "p1", 2), Active("s2", "p2", 1)],
        };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        var parts = OnlyGroup(page).Parts;

        page.DropOn(parts[0].Sessions.Single(), parts[1])!();

        await Assert.That(OnlyGroup(page).Parts.Select(part => string.Join(",", part.Sessions.Select(session => session.SessionId))))
            .IsEquivalentTo(accepted ? new[] { "", "s1,s2" } : ["s1", "s2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    });

    /// While a row is dragged the page holds its rebuilds, so a change made meanwhile shows only once the drag ends.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_change_during_a_drag_shows_once_the_drag_ends() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var directory = new FakeAgentDirectory();
        using var page = Page(new FakeWorkItemPageApi(), directory);

        page.HoldRebuilds(true);
        await OnlyGroup(page).Parts.Single().SetStatusCommand.Execute("in_review");

        await Assert.That(OnlyGroup(page).Status).IsEqualTo(WorkStatus.InProgress);
        page.HoldRebuilds(false);
        await Assert.That(OnlyGroup(page).Status).IsEqualTo(WorkStatus.InReview);
    });

    /// A refused order puts the slice back and says so.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refused_order_puts_the_slice_back() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Accepts = false, Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "open")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);

        Run(page, OnlyGroup(page).Parts[1], LucideIconKind.ArrowUp);

        await Assert.That(Ids(OnlyGroup(page))).IsEquivalentTo(["p1", "p2"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(page.Message).IsEqualTo("Couldn't move that slice");
    });

    /// What each drop sends: a slice onto another status's group takes that status once confirmed, a session onto
    /// another slice moves there at once, a drop where the thing already is stays, and a slice can't go onto a slice.
    /// Sessions from elsewhere, such as the rail, come as ids: one alone drops as a session on the page would, and
    /// several onto a slice move at once.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("slice onto another slice", "p1", "p3", "<none>")]
    [Arguments("slice onto another status's group", "p1", "in_review", "asked, status p1 in_review")]
    [Arguments("slice onto its own status's group", "p1", "open", "<stay>")]
    [Arguments("session onto another slice", "s1", "p3", "move s1 to p3")]
    [Arguments("session onto its own slice", "s1", "p1", "<stay>")]
    [Arguments("sessions from elsewhere onto a slice", "outside:x9,s1", "p3", "move x9 to p3;move s1 to p3")]
    [Arguments("sessions from elsewhere onto the slice they are in", "outside:s1", "p1", "<stay>")]
    [Arguments("a session from elsewhere onto a status's group", "outside:x9", "in_review", "asked, add Untitled session;move x9 to p9;status p9 in_review")]
    public Task Each_drop_sends_what_it_changes(string _, string dragged, string target, string calls) =>
        AvaloniaSession.WithImmediateRxScheduler(async () => {
            var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "open"), FakeWorkItemPageApi.Part("p3", "in_review")] };
            using var directory = new FakeAgentDirectory();
            using var page = Page(api, directory);
            object Find(string key) =>
                page.Groups.FirstOrDefault(g => g.Key == key) as object
                ?? page.Groups.OfType<WorkItemPageStatusGroup>().SelectMany(g => g.Parts).FirstOrDefault(p => p.Id == key) as object
                ?? page.Groups.OfType<WorkItemPageStatusGroup>().SelectMany(g => g.Parts).SelectMany(p => p.Sessions).First(s => s.SessionId == key);

            var drop = page.DropOn(dragged.StartsWith("outside:", StringComparison.Ordinal) ? dragged["outside:".Length..].Split(',') : Find(dragged), Find(target));
            drop?.Invoke();
            var asked = page.DropPrompt is not null;
            if (asked) await page.ConfirmDropCommand.Execute();

            await Assert.That(drop is null ? "<none>" : drop == WorkItemPageViewModel.Stay ? "<stay>" : (asked ? "asked, " : "") + string.Join(";", api.Calls))
                .IsEqualTo(calls);
        });

    /// A drop onto a group sends nothing until confirmed, and nothing at all when cancelled.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_cancelled_drop_onto_a_group_sends_nothing() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        var api = new FakeWorkItemPageApi { Parts = [FakeWorkItemPageApi.Part("p1", "open"), FakeWorkItemPageApi.Part("p2", "done")] };
        using var directory = new FakeAgentDirectory();
        using var page = Page(api, directory);
        var groups = page.Groups.OfType<WorkItemPageStatusGroup>().ToDictionary(group => group.Status);

        page.DropOn(groups[WorkStatus.Open].Parts.Single(), groups[WorkStatus.Done])!();

        await Assert.That(page.DropPrompt).IsNotNull();
        await page.CancelDropCommand.Execute();
        await Assert.That(page.DropPrompt).IsNull();
        await Assert.That(api.Calls).IsEmpty();
    });
}
