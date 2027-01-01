using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Pages;
using Capacitor.App.ViewModels.Pages.SessionsPage;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels.Pages.SessionsPage;

public class SessionsPageViewModelTests {
    static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
    static readonly RailProject Kcap = new("p1", "kcap", ["h"]);

    /// 49 sessions an hour apart, the two most recent in progress.
    static RepoSessionDto[] Sessions() => [.. Enumerable.Range(0, 49).Select(i => new RepoSessionDto {
        SessionId = $"s{i}", Title = $"Session {i}", Status = i < 2 ? "active" : "ended",
        StartedAt = Now.AddHours(-i - 1), LastActivityAt = Now.AddHours(-i), EndedAt = i < 2 ? null : Now.AddHours(-i),
        Repo = new() { Hash = "h", Owner = "kurrent-io", Name = "kcap-cli" },
    })];

    static Task Run(Func<FakeServerSessionsService, BehaviorSubject<(RailScope, RailProject?)>, List<string>, SessionsPageViewModel, Task> body,
            RepoSessionDto[]? listed = null) =>
        AvaloniaSession.WithImmediateRxScheduler(async () => {
            var all = listed ?? Sessions();
            using var sessions = new FakeServerSessionsService {
                Page = query => new([.. all.Skip(query.Offset).Take(query.Limit)], all.Length),
            };
            using var filter = new BehaviorSubject<(RailScope, RailProject?)>((RailScope.Mine, Kcap));
            var opened = new List<string>();
            using var page = new SessionsPageViewModel(sessions, filter, new FakeTimeProvider(Now), opened.Add);
            await body(sessions, filter, opened, page);
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_page_lists_the_projects_sessions_by_day_and_pages_downwards() => Run(async (sessions, _, _, page) => {
        await Assert.That(page.Heading).IsEqualTo("Sessions · kcap");
        await Assert.That(sessions.PageCalls.Single()).IsEqualTo(new ServerSessionsQuery("all", "me", 20, 0, "p1"));
        await Assert.That(page.DateSections.Select(section => $"{section.Label}:{section.Rows.Count}")).IsEquivalentTo(["Today:13", "Yesterday:7"], CollectionOrdering.Matching);
        await Assert.That(page.DateSections[0].Rows[0].Title).IsEqualTo("Session 0");
        await Assert.That(page.CanShowMore).IsTrue();

        await page.ShowMoreCommand.Execute();
        var shown = page.DateSections[0].Rows[0];
        await page.ShowMoreCommand.Execute();

        await Assert.That(page.DateSections.Select(section => $"{section.Label}:{section.Rows.Count}"))
            .IsEquivalentTo(["Today:13", "Yesterday:24", "Previous 7 days:12"], CollectionOrdering.Matching);
        await Assert.That(page.DateSections[0].Rows[0]).IsSameReferenceAs(shown);
        await Assert.That(page.CanShowMore).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_row_names_its_repo_work_item_and_part_and_opens_its_session() => Run(async (_, _, opened, page) => {
        var rows = page.DateSections.Single().Rows;
        await Assert.That(rows[0].Subtitle).IsEqualTo("kcap-cli · Desktop: offline queue · Retry on reconnect");
        await Assert.That(rows[0].LastActiveText).IsEqualTo("2h ago");
        await Assert.That(rows[1].Subtitle).IsEqualTo("kcap-cli");

        await page.OpenSessionCommand.Execute(rows[1]);
        await Assert.That(opened).IsEquivalentTo(["s1"]);
    }, [
        Sessions()[2] with {
            WorkItem = new() {
                WorkItemId = "w1", Title = "Desktop: offline queue",
                Part = new() { WorkItemId = "w1-p", Title = "Retry on reconnect" },
            },
        },
        Sessions()[1],
    ]);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_page_follows_the_rails_scope_and_project() => Run(async (sessions, filter, _, page) => {
        filter.OnNext((RailScope.Team, null));

        await Assert.That(page.Heading).IsEqualTo("Sessions");
        await Assert.That(page.Owner).IsEqualTo(PageFilterOption.AnyOwner);
        await Assert.That(sessions.PageCalls[^1]).IsEqualTo(new ServerSessionsQuery("all", null, 20, 0, null));
        await Assert.That(page.DateSections.Sum(section => section.Rows.Count)).IsEqualTo(20);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Only_another_account_signing_in_reads_the_page_again() => Run(async (sessions, _, _, page) => {
        sessions.ViewerUserIdSubject.OnNext("u1");
        sessions.ViewerUserIdSubject.OnNext(null);
        sessions.ViewerUserIdSubject.OnNext("u1");
        await Assert.That(sessions.PageCalls).Count().IsEqualTo(1);

        sessions.Page = _ => new([], 0);
        sessions.ViewerUserIdSubject.OnNext("u2");
        await Assert.That(sessions.PageCalls).Count().IsEqualTo(2);
        await Assert.That(page.DateSections).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_first_page_drops_the_last_scopes_count() => Run(async (sessions, filter, _, page) => {
        await Assert.That(page.Count).IsEqualTo("49 sessions");
        sessions.Page = _ => new(null, 0);

        filter.OnNext((RailScope.Team, null));

        await Assert.That(page.Message).IsEqualTo("Couldn't load sessions");
        await Assert.That(page.Count).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_page_keeps_the_rows_and_show_more_asks_again() => Run(async (sessions, _, _, page) => {
        var answer = sessions.Page;
        sessions.Page = _ => new(null, 0);
        await page.ShowMoreCommand.Execute();
        await Assert.That(page.Message).IsEqualTo("Couldn't load sessions");
        await Assert.That(page.DateSections.Sum(section => section.Rows.Count)).IsEqualTo(20);

        sessions.Page = answer;
        await page.ShowMoreCommand.Execute();
        await Assert.That(sessions.PageCalls[^1].Offset).IsEqualTo(20);
        await Assert.That(page.Message).IsNull();
        await Assert.That(page.DateSections.Sum(section => section.Rows.Count)).IsEqualTo(40);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Search_and_the_work_item_filter_narrow_the_rows_read_and_the_owner_filter_asks_the_server() => Run(async (sessions, _, _, page) => {
        await Assert.That(page.WorkItems.Select(choice => choice.Label))
            .IsEquivalentTo(["Any", "None", "Desktop: offline queue"], CollectionOrdering.Matching);
        await Assert.That(page.Owners.Select(choice => choice.Label)).IsEquivalentTo(["Anyone", "You", "Ada"], CollectionOrdering.Matching);
        await Assert.That(page.Count).IsEqualTo("3 sessions");

        page.WorkItem = page.WorkItems[2];
        await Assert.That(page.DateSections.SelectMany(section => section.Rows).Select(row => row.SessionId)).IsEquivalentTo(["s2"]);
        page.WorkItem = SessionsPageViewModel.NoWorkItem;
        page.Search = "session 3";
        await Assert.That(page.DateSections.SelectMany(section => section.Rows).Select(row => row.SessionId)).IsEquivalentTo(["s3"]);
        await Assert.That(page.Count).IsEqualTo("1 of 3 loaded");
        page.Search = "nothing like it";
        await Assert.That(page.Message).IsEqualTo("No sessions match");

        page.Owner = page.Owners[2];
        await Assert.That(sessions.PageCalls[^1]).IsEqualTo(new ServerSessionsQuery("all", "github:1", 20, 0, "p1"));
    }, [
        Sessions()[2] with {
            WorkItem = new() { WorkItemId = "w1", Title = "Desktop: offline queue" },
            Owner = new() { UserId = "github:1", DisplayName = "Ada" },
        },
        Sessions()[3],
        Sessions()[4],
    ]);

    /// A row shows no owner on the viewer's sessions, but the viewer's name still finds them.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Searching_the_viewers_own_name_finds_their_sessions() => Run(async (sessions, filter, _, page) => {
        sessions.ViewerIdsSubject.OnNext(new HashSet<string>(StringComparer.Ordinal) { "github:1" });
        filter.OnNext((RailScope.Team, null));
        await Assert.That(page.DateSections[0].Rows[0].OwnerName).IsNull();

        page.Search = "ada";
        await Assert.That(page.DateSections.SelectMany(section => section.Rows).Select(row => row.SessionId)).IsEquivalentTo(["s2"]);
    }, [
        Sessions()[2] with { Owner = new() { UserId = "github:1", DisplayName = "Ada" } },
        Sessions()[3],
    ]);

    [Test]
    [Arguments(0, "Today")]
    [Arguments(1, "Yesterday")]
    [Arguments(7, "Previous 7 days")]
    [Arguments(30, "Previous 30 days")]
    [Arguments(31, "December 2025")]
    public async Task Rows_group_by_how_long_ago_they_ran(int daysAgo, string label) {
        var today = new DateOnly(2026, 1, 10);
        await Assert.That(SessionsPageViewModel.GetDateSectionLabel(today.AddDays(-daysAgo), today)).IsEqualTo(label);
    }
}
