using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Cli.Core.PullRequests;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.Views;

[NotInParallel("AvaloniaSession")]
public class UnifiedPullRequestReaderTests {
    [Test]
    public Task In_Modern_glass_the_page_scrolls_under_the_session_header_and_jumps_land_below_it() => RunOnUiAsync(async () => {
        using var appearance = new AppearanceScope();
        appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Classic);
        Application.Current!.Resources[PullRequestReaderHost.UnifiedReaderResource] = true;
        try {
            PullRequestContextViewModel? model = null;
            await using var scene = await DocsShotScenes.MainWindowAsync(arrange: vm => {
                vm.OpenSessionPullRequest("a1", AgentOrigin.Local, PullRequestWire.Subject(NorthwindPullRequestSource.Link));
                model = ((WorkspaceViewModel)vm.CurrentWorkspace!).PullRequests!;
                return Task.CompletedTask;
            });
            var window = scene.Window;
            window.Height = 760;
            window.Show();
            UnifiedPullRequestReader? reader = null;
            await WorkspaceFixtures.WaitUntilAsync(() => {
                AppearanceScope.Pump(window);
                reader = window.GetVisualDescendants().OfType<UnifiedPullRequestReader>().FirstOrDefault();
                return model is { CanReveal: true, IsReading: false } && reader?.DataContext is UnifiedPullRequestPage { ShowContent: true };
            }, what: "the unified reader");
            var header = window.GetVisualDescendants().OfType<Border>().First(border => border.Name == "SessionHeader");
            var host = window.GetVisualDescendants().OfType<PullRequestReaderHost>().Single();
            var unified = reader!;
            var scroll = unified.FindControl<ScrollViewer>("PageScroll")!;
            double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
            double HeaderBottom() => header.TranslatePoint(new Point(0, header.Bounds.Height), window)!.Value.Y;

            // Classic keeps the page below the header.
            await Assert.That(Top(host)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);

            appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Modern);
            AppearanceScope.Pump(window);
            AppearanceScope.Pump(window);
            await Assert.That(Top(host)).IsLessThanOrEqualTo(Top(header) + 0.5);
            await Assert.That(scroll.Offset.Y).IsEqualTo(0);
            var title = unified.FindControl<TextBlock>("OverviewHeading")!;
            await Assert.That(Top(title)).IsGreaterThanOrEqualTo(HeaderBottom());

            var page = (UnifiedPullRequestPage)unified.DataContext!;
            page.Jump("reviewers");
            await WorkspaceFixtures.WaitUntilAsync(() => {
                AppearanceScope.Pump(window);
                return scroll.Offset.Y > 0;
            }, what: "the jump to reviewers");
            var reviewers = unified.FindControl<UnifiedPullRequestGroupView>("Reviewers")!;
            await Assert.That(Top(reviewers)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
            await Assert.That(Top(reviewers)).IsLessThanOrEqualTo(HeaderBottom() + 2);

            appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Classic);
            AppearanceScope.Pump(window);
            await Assert.That(Top(host)).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
        } finally {
            Application.Current.Resources.Remove(PullRequestReaderHost.UnifiedReaderResource);
        }
    });

    [Test]
    public Task Returning_focus_to_the_page_keeps_the_restored_reading_position() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        h.Window.Height = 520;
        h.Source.PageItems = (section, _, _) => section == "conversation"
            ? Enumerable.Range(1, 14).Select(object (index) => new PullRequestCommentDto {
                Id = $"comment-{index}", Body = $"General comment {index}", Availability = "available" }).ToArray()
            : null;
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var page = (UnifiedPullRequestPage)reader.DataContext!;
        var scroll = reader.FindControl<ScrollViewer>("PageScroll")!;
        page.Jump("conversation");
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        var comments = reader.FindControl<UnifiedPullRequestGroupView>("GeneralComments")!;
        // Read well past the section's heading, so focusing that heading would have to scroll back.
        scroll.Offset = new Vector(0, scroll.Offset.Y + 400);
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.Anchor.Section).IsEqualTo("conversation");
        await Assert.That(comments.Heading.TranslatePoint(default, scroll)!.Value.Y).IsLessThan(0);
        var offset = scroll.Offset.Y;
        // Focus elsewhere first, as when the reader is replaced, so restoring it is a new focus event.
        var refresh = reader.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Refresh"));
        await Assert.That(refresh.Focus(NavigationMethod.Tab)).IsTrue();
        AppearanceScope.Pump(h.Window);
        await Assert.That(scroll.Offset.Y).IsEqualTo(offset);

        reader.FocusReader();
        AppearanceScope.Pump(h.Window);

        await Assert.That(comments.Heading.IsFocused).IsTrue();
        await Assert.That(scroll.Offset.Y).IsEqualTo(offset);
    });

    [Test]
    public Task A_jump_to_a_section_that_is_gone_does_not_take_focus_when_it_returns() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        void NextOverview(bool mergeable) => h.Source.OverviewResponses.Enqueue((subject, _) => {
            var read = h.Source.Overview(subject);
            return Task.FromResult(read with { Data = read.Data! with { Mergeable = mergeable } });
        });
        NextOverview(mergeable: true);
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var conflicts = reader.FindControl<TextBlock>("ConflictsHeading")!;
        await Assert.That(conflicts.IsEffectivelyVisible).IsFalse();
        ((UnifiedPullRequestPage)reader.DataContext!).Jump("conflicts");
        AppearanceScope.Pump(h.Window);
        var refresh = reader.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Refresh"));
        await Assert.That(refresh.Focus(NavigationMethod.Tab)).IsTrue();

        NextOverview(mergeable: false);
        h.Time.Advance(TimeSpan.FromSeconds(26));
        await WorkspaceFixtures.WaitUntilAsync(() => {
            AppearanceScope.Pump(h.Window);
            return h.Model is { HasConflicts: true, IsReading: false } && conflicts.IsEffectivelyVisible;
        }, what: "the conflict");
        AppearanceScope.Pump(h.Window);

        await Assert.That(conflicts.IsFocused).IsFalse();
        await Assert.That(refresh.IsFocused).IsTrue();
    });

    [Test]
    public Task The_disclosure_toggle_tells_hover_press_and_on_apart() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var threads = reader.FindControl<UnifiedPullRequestGroupView>("FileThreads")!;
        ((UnifiedPullRequestPage)reader.DataContext!).Jump("threads");
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        var toggle = threads.GetVisualDescendants().OfType<ToggleButton>().Single(item => Equals(item.Content, "Show resolved"));
        await Assert.That(toggle.IsEnabled).IsTrue();
        var presenter = toggle.GetVisualDescendants().OfType<ContentPresenter>().First(item => item.Name == "PART_ContentPresenter");
        Color Fill() => ((ISolidColorBrush)presenter.Background!).Color;
        var centre = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), h.Window)!.Value;

        var rest = Fill();
        h.Window.MouseMove(centre);
        AppearanceScope.Pump(h.Window);
        var hover = Fill();
        h.Window.MouseDown(centre, MouseButton.Left);
        AppearanceScope.Pump(h.Window);
        var pressed = Fill();
        h.Window.MouseUp(centre, MouseButton.Left);
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        await Assert.That(toggle.IsChecked).IsTrue();
        // Still under the pointer: being on must read differently from merely hovering.
        var onUnderPointer = Fill();
        h.Window.MouseMove(new Point(1, 1));
        AppearanceScope.Pump(h.Window);
        var on = Fill();

        await Assert.That(hover).IsNotEqualTo(rest);
        await Assert.That(pressed).IsNotEqualTo(hover);
        await Assert.That(on).IsNotEqualTo(rest);
        await Assert.That(on).IsNotEqualTo(hover);
        await Assert.That(onUnderPointer).IsNotEqualTo(hover);
    });

    [Test]
    public Task Disclosing_checks_or_markdown_details_after_a_clamped_jump_keeps_the_control_under_the_pointer() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        h.Window.Height = 760;
        var longDescription = string.Join("\n\n", Enumerable.Range(1, 18).Select(i => $"Paragraph {i} of the pull request description."))
            + "\n\n<details>\n<summary>Benchmark table</summary>\n\n| Case | Latency |\n| --- | --- |\n| Warm | 4 ms |\n\n</details>";
        h.Source.OverviewResponses.Enqueue((subject, _) => {
            var read = h.Source.Overview(subject);
            return Task.FromResult(read with { Data = read.Data! with { Description = longDescription } });
        });
        h.Source.PageItems = (section, _, _) => section == "checks"
            ? Enumerable.Range(0, 7).Select(object (i) => new PullRequestCheckDto {
                Id = i == 0 ? "skip-1" : $"pass-{i}",
                Name = i == 0 ? "Plugin markdown guards" : $"Check {i}",
                AppName = "CI",
                Url = $"https://github.com/acme/api/actions/runs/{i + 1}",
                Outcome = i == 0 ? "skipped" : "success",
                Status = "completed",
                Availability = "available",
            }).ToArray()
            : null;
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var page = (UnifiedPullRequestPage)reader.DataContext!;
        var scroll = reader.FindControl<ScrollViewer>("PageScroll")!;

        // Scroll partway through the tall description and click <details><summary>: PageScroll must not jump to the top of MarkdownView.
        scroll.Offset = new Vector(0, 180);
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        var beforeDetails = scroll.Offset.Y;
        var summary = reader.FindControl<Border>("DescriptionSection")!.GetVisualDescendants()
            .OfType<ToggleButton>().First(button => AutomationProperties.GetName(button) == "Benchmark table");
        var summaryPoint = summary.TranslatePoint(new Point(12, summary.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseDown(summaryPoint, MouseButton.Left);
        h.Window.MouseUp(summaryPoint, MouseButton.Left);
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        await Assert.That(summary.IsChecked).IsTrue();
        await Assert.That(Math.Abs(scroll.Offset.Y - beforeDetails)).IsLessThanOrEqualTo(2);

        // Jump to Checks and expand Passing checks: the toggle stays under the pointer,
        // flips its chevron, and aligns status labels and external-link actions across skipped and passing rows.
        page.Jump("checks");
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        var checks = reader.FindControl<UnifiedPullRequestGroupView>("Checks")!;
        var passing = checks.GetVisualDescendants().OfType<ToggleButton>()
            .Single(item => item.Content?.ToString()?.StartsWith("Passing checks", StringComparison.Ordinal) == true);
        await Assert.That(passing.GetVisualDescendants().OfType<AppIcon>().Single(icon => icon.IsEffectivelyVisible).Kind)
            .IsEqualTo(Lucide.Avalonia.LucideIconKind.ChevronRight);
        var passingTopBefore = passing.TranslatePoint(default, scroll)!.Value.Y;
        var passingCentre = passing.TranslatePoint(new Point(passing.Bounds.Width / 2, passing.Bounds.Height / 2), h.Window)!.Value;
        h.Window.MouseDown(passingCentre, MouseButton.Left);
        h.Window.MouseUp(passingCentre, MouseButton.Left);
        AppearanceScope.Pump(h.Window);
        AppearanceScope.Pump(h.Window);
        await Assert.That(passing.IsChecked).IsTrue();
        await Assert.That(passing.GetVisualDescendants().OfType<AppIcon>().Single(icon => icon.IsEffectivelyVisible).Kind)
            .IsEqualTo(Lucide.Avalonia.LucideIconKind.ChevronDown);
        var passingTopAfter = passing.TranslatePoint(default, scroll)!.Value.Y;
        await Assert.That(Math.Abs(passingTopAfter - passingTopBefore)).IsLessThanOrEqualTo(2);

        var statusLabels = checks.GetVisualDescendants().OfType<PullRequestStatusLabel>().Where(label => label.IsEffectivelyVisible).ToArray();
        await Assert.That(statusLabels.Length).IsGreaterThanOrEqualTo(2);
        var firstStatusX = statusLabels[0].TranslatePoint(default, checks)!.Value.X;
        foreach (var label in statusLabels.Skip(1))
            await Assert.That(Math.Abs(label.TranslatePoint(default, checks)!.Value.X - firstStatusX)).IsLessThanOrEqualTo(0.5);

        var skippedRow = checks.FindRow("skip-1")!;
        var rowStatus = skippedRow.GetVisualDescendants().OfType<PullRequestStatusLabel>().Single();
        var rowOpen = skippedRow.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible);
        var statusCentreY = rowStatus.TranslatePoint(new Point(0, rowStatus.Bounds.Height / 2), skippedRow)!.Value.Y;
        var openCentreY = rowOpen.TranslatePoint(new Point(0, rowOpen.Bounds.Height / 2), skippedRow)!.Value.Y;
        await Assert.That(Math.Abs(openCentreY - statusCentreY)).IsLessThanOrEqualTo(1);
        var groupRows = checks.FindControl<ItemsControl>("GroupRows")!;
        var openLeftInRows = rowOpen.TranslatePoint(default, groupRows)!.Value.X;
        await Assert.That(openLeftInRows).IsGreaterThanOrEqualTo(0);
        await Assert.That(openLeftInRows + rowOpen.Bounds.Width).IsLessThanOrEqualTo(groupRows.Bounds.Width + 0.5);

        // Page sections follow the same order as the Merge status summary items.
        var pageContent = reader.FindControl<StackPanel>("PageContent")!;
        double SectionTop(Control control) => control.TranslatePoint(default, pageContent)!.Value.Y;
        var orderedSections = new Control[] {
            reader.FindControl<Border>("DescriptionSection")!,
            checks,
            reader.FindControl<UnifiedPullRequestGroupView>("Reviewers")!,
            reader.FindControl<UnifiedPullRequestGroupView>("SubmittedReviews")!,
            reader.FindControl<UnifiedPullRequestGroupView>("FileThreads")!,
            reader.FindControl<UnifiedPullRequestGroupView>("GeneralComments")!,
        };
        for (var i = 1; i < orderedSections.Length; i++)
            await Assert.That(SectionTop(orderedSections[i])).IsGreaterThan(SectionTop(orderedSections[i - 1]));
        await Assert.That(AutomationProperties.GetHeadingLevel(checks.Heading)).IsEqualTo(2);
        await Assert.That(AutomationProperties.GetHeadingLevel(reader.FindControl<UnifiedPullRequestGroupView>("Reviewers")!.Heading)).IsEqualTo(3);
    });

    [Test]
    public Task Keyboard_tab_in_Modern_glass_scrolls_focused_controls_clear_of_the_session_header() => RunOnUiAsync(async () => {
        using var appearance = new AppearanceScope();
        appearance.Apply(DesktopTheme.Dark, DesktopLookAndFeel.Modern);
        Application.Current!.Resources[PullRequestReaderHost.UnifiedReaderResource] = true;
        try {
            await using var scene = await DocsShotScenes.MainWindowAsync(arrange: vm => {
                vm.OpenSessionPullRequest("a1", AgentOrigin.Local, PullRequestWire.Subject(NorthwindPullRequestSource.Link));
                return Task.CompletedTask;
            });
            var window = scene.Window;
            window.Height = 620;
            window.Show();
            UnifiedPullRequestReader? reader = null;
            await WorkspaceFixtures.WaitUntilAsync(() => {
                AppearanceScope.Pump(window);
                reader = window.GetVisualDescendants().OfType<UnifiedPullRequestReader>().FirstOrDefault();
                return reader?.DataContext is UnifiedPullRequestPage { ShowContent: true };
            }, what: "unified reader in Modern glass");
            var unified = reader!;
            var scroll = unified.FindControl<ScrollViewer>("PageScroll")!;
            var header = window.GetVisualDescendants().OfType<Border>().First(border => border.Name == "SessionHeader");
            double HeaderBottom() => header.TranslatePoint(new Point(0, header.Bounds.Height), window)!.Value.Y;

            // Scroll down so the top jump buttons sit hidden behind the blurred Modern session header.
            scroll.Offset = new Vector(0, 260);
            AppearanceScope.Pump(window);
            AppearanceScope.Pump(window);
            var checksJump = unified.GetVisualDescendants().OfType<Button>().First(button => Equals(button.Tag, "checks"));
            await Assert.That(checksJump.TranslatePoint(default, window)!.Value.Y).IsLessThan(HeaderBottom());

            await Assert.That(checksJump.Focus(NavigationMethod.Tab)).IsTrue();
            AppearanceScope.Pump(window);
            await Assert.That(checksJump.TranslatePoint(default, window)!.Value.Y).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);

            // Bringing a far-below control into view must land inside the viewport rather than double-counting Offset,
            // and bringing an above-viewport control into view must clear the Modern session header.
            var checks = unified.FindControl<UnifiedPullRequestGroupView>("Checks")!;
            checks.Heading.BringIntoView();
            window.UpdateLayout();
            var headingTop = checks.Heading.TranslatePoint(default, window)!.Value.Y;
            var windowBottom = scroll.TranslatePoint(new Point(0, scroll.Viewport.Height), window)!.Value.Y;
            await Assert.That(headingTop).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
            await Assert.That(headingTop + checks.Heading.Bounds.Height).IsLessThanOrEqualTo(windowBottom + 0.5);

            var overviewHeading = unified.FindControl<TextBlock>("OverviewHeading")!;
            overviewHeading.BringIntoView();
            window.UpdateLayout();
            await Assert.That(overviewHeading.TranslatePoint(default, window)!.Value.Y).IsGreaterThanOrEqualTo(HeaderBottom() - 0.5);
        } finally {
            Application.Current.Resources.Remove(PullRequestReaderHost.UnifiedReaderResource);
        }
    });

    [Test]
    public Task Unloaded_visible_groups_reveal_when_cooldown_clears_and_reader_notes_offer_recheck() => RunOnUiAsync(async () => {
        await using var h = new PullRequestViewTestHost(unified: true);
        h.Window.Height = 980;
        h.Source.ReaderNote = new("GitHub CLI is signed out.", "https://cli.github.com", "Open GitHub CLI");
        h.Source.OverviewResponses.Enqueue((subject, _) => {
            var read = h.Source.Overview(subject);
            return Task.FromResult(read with {
                Data = read.Data! with {
                    Conversation = new() {
                        Availability = new() { Status = "ready", FetchedAt = h.Time.GetUtcNow().UtcDateTime },
                        Count = new() { Kind = "exact", Value = 3 },
                    },
                },
            });
        });
        await h.ShowAsync();
        var reader = (UnifiedPullRequestReader)h.ReaderHost!.Content!;
        var page = (UnifiedPullRequestPage)reader.DataContext!;

        // General comments jump is visible when the overview reports conversation comments, and jumps to GeneralComments.
        var conversationJump = reader.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Tag, "conversation"));
        await Assert.That(conversationJump.IsEffectivelyVisible).IsTrue();
        conversationJump.Focus(NavigationMethod.Tab);
        AppearanceScope.Press(h.Window, PhysicalKey.Enter);
        await h.SettleAsync();
        AppearanceScope.Pump(h.Window);
        await Assert.That(reader.FindControl<UnifiedPullRequestGroupView>("GeneralComments")!.Heading.IsFocused).IsTrue();

        // ReaderNote exposes Recheck, which triggers a refresh.
        var listsBefore = h.Source.Lists;
        h.Time.Advance(TimeSpan.FromSeconds(16));
        var recheck = reader.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "Recheck"));
        recheck.Command!.Execute(null);
        await h.SettleAsync();
        await Assert.That(h.Source.Lists).IsGreaterThan(listsBefore);

        // Switch to PR 1, enter a short cooldown before its visible groups can reveal, and verify they reveal once cooldown expires.
        var retryAt = h.Time.GetUtcNow().UtcDateTime.AddSeconds(15);
        h.Source.OverviewResponses.Enqueue((subject, _) => Task.FromResult(
            h.Source.Overview(subject) with { Kind = PullRequestReadKind.Stale, Reason = "rate_limited", RetryAt = retryAt }));
        h.Model.Selected = h.Model.Choices.Single(choice => choice.Subject.Number == 1);
        await WorkspaceFixtures.WaitUntilAsync(() => page.CoolingDown && !h.Model.IsReading, what: "cooldown entered on PR 1");
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.StaleNote).IsEqualTo(PullRequestContextViewModel.CooldownNote);
        await Assert.That(page.ShowsCooldownNote).IsFalse();
        await Assert.That(h.Source.PageReads.Any(call => call.Number == 1)).IsFalse();

        h.Time.Advance(TimeSpan.FromSeconds(16));
        AppearanceScope.Pump(h.Window);
        await WorkspaceFixtures.WaitUntilAsync(() => {
            AppearanceScope.Pump(h.Window);
            return h.Source.PageReads.Any(call => call is { Number: 1, Section: "reviewers" }) && !h.Model.IsReading;
        }, what: "visible groups revealed after cooldown");

        // A single-group RequestPage right after the deadline clears page.CoolingDown via Notify() before TickCore runs;
        // the queued cooldown-exit tick must still reload other failed visited groups.
        recheck.Command!.Execute(null);
        await h.SettleAsync();
        await Assert.That(page.StaleNote).IsNull();
        var shortCooldownUntil = h.Time.GetUtcNow().UtcDateTime.AddSeconds(10);
        h.Source.PageFailure = section => section == "threads"
            ? (PullRequestReadKind.TransportFailure, "transient", "timeout", shortCooldownUntil) : null;
        page.IncludeResolved = true;
        await h.SettleAsync();
        await Assert.That(page.CoolingDown).IsTrue();
        await Assert.That(page.Threads.HasRows).IsFalse();
        await Assert.That(page.Threads.Note.Length).IsGreaterThan(0);
        var threadReadsBeforeExpiry = h.Source.PageReads.Count(call => call is { Number: 1, Section: "threads" });
        h.Source.PageFailure = null;
        h.Time.Advance(TimeSpan.FromSeconds(10));
        page.Conversation.LoadFirst(refresh: true);
        await Assert.That(page.CoolingDown).IsFalse();
        AppearanceScope.Pump(h.Window);
        await WorkspaceFixtures.WaitUntilAsync(
            () => h.Source.PageReads.Count(call => call is { Number: 1, Section: "threads" }) > threadReadsBeforeExpiry && !h.Model.IsReading,
            what: "visited threads group reloaded on cooldown exit");
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.Threads.HasRows).IsTrue();

        // When a ready snapshot enters grace during a section retry cooldown, both the stale snapshot and cooldown notes show.
        h.Time.Advance(TimeSpan.FromSeconds(6));
        var sectionCooldownUntil = h.Time.GetUtcNow().UtcDateTime.AddSeconds(90);
        h.Source.PageFailure = section => section == "threads"
            ? (PullRequestReadKind.TransportFailure, "transient", "timeout", sectionCooldownUntil) : null;
        recheck.Command!.Execute(null);
        await h.SettleAsync();
        await Assert.That(page.CoolingDown).IsTrue();
        h.Time.Advance(TimeSpan.FromSeconds(31));
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.StaleNote).IsEqualTo("Showing an earlier snapshot.");
        await Assert.That(page.ShowsCooldownNote).IsTrue();

        // An unrelated notice during cooldown must not hide the cooldown explanation for the disabled Refresh button.
        h.Source.PageFailure = null;
        h.Time.Advance(TimeSpan.FromSeconds(60));
        await WorkspaceFixtures.WaitUntilAsync(() => !page.CoolingDown && !h.Model.IsReading, what: "section cooldown cleared");
        h.Time.Advance(TimeSpan.FromSeconds(4));
        var deniedRetryUntil = h.Time.GetUtcNow().UtcDateTime.AddSeconds(30);
        h.Source.OverviewResponses.Enqueue((subject, _) => Task.FromResult(
            new PullRequestRead<PullRequestOverviewDto>(PullRequestReadKind.Unavailable, Subject: subject,
                AccessFailure: "denied", Reason: "github_access_denied", RetryAt: deniedRetryUntil)));
        recheck.Command!.Execute(null);
        await WorkspaceFixtures.WaitUntilAsync(() => h.Model is { HasNotice: true, IsReading: false }, what: "access-denied notice during cooldown");
        AppearanceScope.Pump(h.Window);
        await Assert.That(page.CoolingDown).IsTrue();
        await Assert.That(h.Model.Notice).IsNotEqualTo(PullRequestContextViewModel.CooldownNote);
        await Assert.That(page.ShowsCooldownNote).IsTrue();
    });
}
