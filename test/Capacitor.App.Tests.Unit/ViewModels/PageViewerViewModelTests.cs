using System.Reactive.Linq;
using System.Windows.Input;
using Avalonia.Threading;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Pages;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// What the in-app page viewer shows for each content read, the browser fallback when no WebView
/// can host the page, and which WebView navigations it lets through.
public class PageViewerViewModelTests {
    const string Id = "01ec";
    const string BrowserUrl = "https://srv.test/pages/01ec";

    static ArtefactDto Page(string title = "Release checklist") =>
        new(Id, title, "u1", "org", 3, DateTimeOffset.UtcNow, true, null, null, BrowserUrl);

    sealed class Harness {
        public FakePageContentSource Source { get; } = new();
        public RecordingOpener Opener { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public PageViewerViewModel Vm { get; }

        public Harness(bool webViewAvailable = true) =>
            Vm = new PageViewerViewModel(Source, Id, BrowserUrl, Opener, Time, webViewAvailable);
    }

    [Test]
    public async Task Found_page_is_ready_with_its_title_and_a_sandboxed_srcdoc_frame() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p class=\"x\">Tom & Jerry</p>"));

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Ready);
        await Assert.That(h.Vm.Title).IsEqualTo("Release checklist");
        await Assert.That(h.Vm.Html).Contains("sandbox=\"allow-scripts allow-popups\"");
        await Assert.That(h.Vm.Html).Contains("&lt;p class=&quot;x&quot;&gt;Tom &amp; Jerry&lt;/p&gt;\"");
        await Assert.That(h.Source.ContentRequested).IsEquivalentTo(new[] { (Id, (int?)null) });
    }

    [Test]
    public async Task The_byline_shows_only_while_the_page_does() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));
        await Assert.That(h.Vm.Byline).IsNull();

        await h.Vm.LoadAsync(CancellationToken.None);
        await Assert.That(h.Vm.Byline).IsEqualTo("Owned by you");

        h.Vm.SignedOut();
        await Assert.That(h.Vm.Byline).IsNull();
    }

    [Test]
    public async Task Closing_the_page_takes_its_byline_away() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));
        await h.Vm.LoadAsync(CancellationToken.None);
        var seen = new List<string?>();
        h.Vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PageViewerViewModel.Byline)) seen.Add(h.Vm.Byline); };

        h.Vm.Close();

        await Assert.That(seen).IsEquivalentTo(new string?[] { null });
    }

    [Test]
    public async Task Every_load_binds_a_fresh_nonce_into_its_host_document() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"), new PageContentRead.Found(Page(), 3, "<p>a</p>"));

        await h.Vm.LoadAsync(CancellationToken.None);
        var first = h.Vm.Nonce;
        await Assert.That(first).IsNotNull();
        await Assert.That(h.Vm.Html).Contains(first!);

        await h.Vm.LoadAsync(CancellationToken.None);
        await Assert.That(h.Vm.Nonce).IsNotEqualTo(first);
        await Assert.That(h.Vm.Html).Contains(h.Vm.Nonce!);
        await Assert.That(h.Vm.Html).DoesNotContain(first!);
    }

    [Test]
    public async Task A_found_page_reads_results_access_before_it_is_ready() {
        var h = new Harness();
        h.Source.Access = PageResultsAccess.Hidden;
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Source.AccessChecks).IsEqualTo(1);
        await Assert.That(h.Vm.Access).IsEqualTo(PageResultsAccess.Hidden);
    }

    [Test]
    public async Task A_signed_out_access_check_signs_the_viewer_out_without_the_page() {
        var h = new Harness();
        h.Source.Access = PageResultsAccess.SignedOut;
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.SignedOut);
        await Assert.That(h.Vm.Html).IsNull();
        await Assert.That(h.Vm.Nonce).IsNull();
        await Assert.That(h.Vm.CreateBridge(_ => Task.CompletedTask)).IsNull();
    }

    [Test]
    public async Task The_bridge_answers_for_the_loaded_page_and_nonce() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));
        await h.Vm.LoadAsync(CancellationToken.None);
        var posts = new List<string>();

        await using var bridge = h.Vm.CreateBridge(json => { posts.Add(json); return Task.CompletedTask; })!;
        await bridge.OnNativeMessageAsync($$$"""{"nonce":"{{{h.Vm.Nonce}}}","data":{"kcap":"v1","type":"ready"}}""");

        await Assert.That(posts.Count).IsGreaterThan(0);
        await Assert.That(h.Source.BridgeRequested[0]).IsEqualTo(("mine", Id, 3, (System.Text.Json.JsonElement?)null));
    }

    static async Task<PageBridge> ReadyAsync(Harness h, List<string>? posts = null) {
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));
        await h.Vm.LoadAsync(CancellationToken.None);
        return h.Vm.CreateBridge(json => { posts?.Add(json); return Task.CompletedTask; })!;
    }

    static Task PageSubmits(Harness h, PageBridge bridge, string payload) => SubmitsAs(h.Vm.Nonce!, bridge, payload);

    static void WaitOutTheArmDelay(Harness h) {
        h.Time.Advance(PageAnswerViewModel.ArmDelay);
        Dispatcher.UIThread.RunJobs();
    }

    static bool CanSend(Harness h) => ((ICommand)h.Vm.PendingAnswer!.SendCommand).CanExecute(null);

    static async Task SubmitsAs(string nonce, PageBridge bridge, string payload) {
        await bridge.OnNativeMessageAsync("{\"nonce\":\"" + nonce + "\",\"data\":{\"kcap\":\"v1\",\"type\":\"submit\",\"payload\":" + payload + "}}");
        Dispatcher.UIThread.RunJobs();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_pages_submit_waits_for_the_viewer_and_sends_what_was_shown() => RunOnUiAsync(async () => {
        var h = new Harness();
        await using var bridge = await ReadyAsync(h);

        await PageSubmits(h, bridge, """{"choice":"b"}""");
        var answer = h.Vm.PendingAnswer!;
        await Assert.That(answer.Fields).IsEquivalentTo(new[] { new PageAnswerField("choice", "b") });
        await Assert.That(h.Source.BridgeRequested).IsEmpty();

        WaitOutTheArmDelay(h);
        await answer.SendCommand.Execute();

        await Assert.That(h.Vm.PendingAnswer).IsNull();
        await Assert.That(h.Source.BridgeRequested.Single().Payload!.Value.GetRawText()).IsEqualTo("""{"choice":"b"}""");
    });

    /// Without the wait restarting, script could swap the answer under a click already on its way.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_newer_submit_replaces_the_shown_answer_and_cannot_be_sent_at_once() => RunOnUiAsync(async () => {
        var h = new Harness();
        await using var bridge = await ReadyAsync(h);
        await PageSubmits(h, bridge, """{"choice":"a"}""");
        WaitOutTheArmDelay(h);
        await Assert.That(CanSend(h)).IsTrue();

        await PageSubmits(h, bridge, """{"choice":"b"}""");

        await Assert.That(h.Vm.PendingAnswer!.Fields.Single().Value).IsEqualTo("b");
        await Assert.That(CanSend(h)).IsFalse();
        WaitOutTheArmDelay(h);
        await Assert.That(CanSend(h)).IsTrue();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Discarding_an_answer_sends_nothing_and_tells_the_page() => RunOnUiAsync(async () => {
        var h = new Harness();
        var posts = new List<string>();
        await using var bridge = await ReadyAsync(h, posts);
        await PageSubmits(h, bridge, """{"choice":"b"}""");

        await h.Vm.PendingAnswer!.DiscardCommand.Execute();

        await Assert.That(h.Vm.PendingAnswer).IsNull();
        await Assert.That(h.Source.BridgeRequested).IsEmpty();
        await Assert.That(posts.Single()).Contains("\"accepted\":false");
    });

    [Test]
    [Arguments("reload")]
    [Arguments("signed out")]
    [Arguments("closed")]
    [Arguments("bridge released")]
    [Arguments("new bridge")]
    [NotInParallel("AvaloniaSession")]
    public Task A_waiting_answer_goes_with_the_page_that_asked(string how) => RunOnUiAsync(async () => {
        var h = new Harness();
        await using var bridge = await ReadyAsync(h);
        await PageSubmits(h, bridge, """{"choice":"b"}""");
        await Assert.That(h.Vm.PendingAnswer).IsNotNull();
        var nonce = h.Vm.Nonce;

        switch (how) {
            case "reload":     await h.Vm.LoadAsync(CancellationToken.None); break;
            case "signed out": h.Vm.SignedOut(); break;
            case "bridge released": h.Vm.ReleaseBridge(); break;
            case "closed":     h.Vm.Close(); break;
            default:           h.Vm.CreateBridge(_ => Task.CompletedTask); break;
        }

        await Assert.That(h.Vm.PendingAnswer).IsNull();
        await SubmitsAs(nonce!, bridge, "{}");
        await Assert.That(h.Vm.PendingAnswer).IsNull();
    });

    [Test]
    public async Task No_bridge_exists_without_a_loaded_page() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.NotFound());
        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.CreateBridge(_ => Task.CompletedTask)).IsNull();
        await Assert.That(h.Vm.Nonce).IsNull();
    }

    [Test]
    public async Task An_unusable_webview_drops_the_page_and_falls_back_to_the_browser() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>a</p>"));
        await h.Vm.LoadAsync(CancellationToken.None);

        h.Vm.WebViewUnusable();

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.NoWebView);
        await Assert.That(h.Vm.Html).IsNull();
        await Assert.That(h.Vm.CreateBridge(_ => Task.CompletedTask)).IsNull();
    }

    [Test]
    public async Task Missing_page_is_not_found_with_no_document() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.NotFound());

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.NotFound);
        await Assert.That(h.Vm.Html).IsNull();
    }

    [Test]
    public async Task Signed_out_and_unreachable_reads_keep_their_own_states() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.SignedOut(), new PageContentRead.Unreachable());

        await h.Vm.LoadAsync(CancellationToken.None);
        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.SignedOut);

        await h.Vm.LoadAsync(CancellationToken.None);
        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Unreachable);
    }

    [Test]
    public async Task Without_a_webview_the_viewer_reads_nothing() {
        var h = new Harness(webViewAvailable: false);

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.NoWebView);
        await Assert.That(h.Source.ContentRequested).IsEmpty();
        await Assert.That(h.Vm.Html).IsNull();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Open_in_browser_hands_the_page_url_to_the_opener() {
        await RunOnUiAsync(async () => {
            var h = new Harness(webViewAvailable: false);

            await h.Vm.OpenInBrowserCommand.Execute();

            await Assert.That(h.Opener.Opened).IsEquivalentTo(new[] { BrowserUrl });
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Reload_reads_the_page_again() {
        await RunOnUiAsync(async () => {
            var h = new Harness();
            h.Source.EnqueueContent(new PageContentRead.Unreachable(), new PageContentRead.Found(Page("v2"), 4, "<p>v2</p>"));
            await h.Vm.LoadAsync(CancellationToken.None);

            await h.Vm.ReloadCommand.Execute();

            await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Ready);
            await Assert.That(h.Vm.Title).IsEqualTo("v2");
            await Assert.That(h.Source.ContentRequested.Count).IsEqualTo(2);
        });
    }

    [Test]
    public async Task A_superseded_load_does_not_overwrite_the_newer_one() {
        var h = new Harness();
        var slow = h.Source.ContentGate();
        h.Source.EnqueueContent(new PageContentRead.Found(Page("newer"), 4, "<p>new</p>"));

        var first = h.Vm.LoadAsync(CancellationToken.None);
        await h.Vm.LoadAsync(CancellationToken.None);
        slow.SetResult(new PageContentRead.Found(Page("older"), 3, "<p>old</p>"));
        await first;

        await Assert.That(h.Vm.Title).IsEqualTo("newer");
        await Assert.That(h.Vm.Html).Contains("new");
    }

    [Test]
    [Arguments("about:blank")]
    [Arguments("about:srcdoc")]
    [Arguments("about:srcdoc#results")]
    public async Task The_host_load_and_the_frame_document_navigate_in_place(string url) {
        var h = new Harness();

        await Assert.That(h.Vm.CancelNavigation(new Uri(url))).IsFalse();
        await Assert.That(h.Opener.Opened).IsEmpty();
    }

    [Test]
    [Arguments("about:blank#results")]
    [Arguments("about:srcdoc?x")]
    public async Task Other_documents_on_the_host_schemes_are_cancelled(string url) {
        var h = new Harness();

        await Assert.That(h.Vm.CancelNavigation(new Uri(url))).IsTrue();
        await Assert.That(h.Vm.PendingExternalUrl).IsNull();
    }

    [Test]
    public async Task A_cancelled_navigation_opens_nothing_and_waits_for_a_click() {
        var h = new Harness();

        await Assert.That(h.Vm.CancelNavigation(new Uri("https://example.test/a"))).IsTrue();

        await Assert.That(h.Opener.Opened).IsEmpty();
        await Assert.That(h.Vm.PendingExternalUrl).IsEqualTo("https://example.test/a");
        await Assert.That(h.Vm.PendingPrompt).IsEqualTo("This page wants to open example.test");
    }

    [Test]
    public async Task The_latest_navigation_is_the_pending_one() {
        var h = new Harness();

        h.Vm.CancelNavigation(new Uri("https://example.test/a"));
        h.Vm.CancelNavigation(new Uri("https://other.test/b"));

        await Assert.That(h.Vm.PendingExternalUrl).IsEqualTo("https://other.test/b");
    }

    [Test]
    public async Task Unopenable_targets_never_become_pending() {
        var h = new Harness();

        await Assert.That(h.Vm.CancelNavigation(new Uri("javascript:alert(1)"))).IsTrue();
        await Assert.That(h.Vm.CancelNavigation(new Uri("file:///etc/passwd"))).IsTrue();
        await Assert.That(h.Vm.CancelNavigation(null)).IsTrue();
        h.Vm.OpenNewWindow(new Uri("data:text/html,x"));

        await Assert.That(h.Vm.PendingExternalUrl).IsNull();
        await Assert.That(h.Opener.Opened).IsEmpty();
    }

    [Test]
    public async Task A_new_window_request_is_held_like_a_navigation() {
        var h = new Harness();

        h.Vm.OpenNewWindow(new Uri("https://example.test/popup"));

        await Assert.That(h.Opener.Opened).IsEmpty();
        await Assert.That(h.Vm.PendingExternalUrl).IsEqualTo("https://example.test/popup");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Open_sends_the_pending_link_once_and_clears_it() {
        await RunOnUiAsync(async () => {
            var h = new Harness();
            h.Vm.CancelNavigation(new Uri("https://example.test/a"));

            await h.Vm.OpenPendingCommand.Execute();
            await h.Vm.OpenPendingCommand.Execute();

            await Assert.That(h.Opener.Opened).IsEquivalentTo(new[] { "https://example.test/a" });
            await Assert.That(h.Vm.PendingExternalUrl).IsNull();
        });
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task Dismiss_clears_the_pending_link_without_opening_it() {
        await RunOnUiAsync(async () => {
            var h = new Harness();
            h.Vm.CancelNavigation(new Uri("https://example.test/a"));

            await h.Vm.DismissPendingCommand.Execute();

            await Assert.That(h.Opener.Opened).IsEmpty();
            await Assert.That(h.Vm.PendingExternalUrl).IsNull();
        });
    }

    [Test]
    public async Task A_new_load_clears_the_pending_link() {
        var h = new Harness();
        h.Vm.CancelNavigation(new Uri("https://example.test/a"));

        await h.Vm.LoadAsync(CancellationToken.None);

        await Assert.That(h.Vm.PendingExternalUrl).IsNull();
    }

    [Test]
    public async Task A_cancelled_first_load_does_not_stay_loading() {
        var h = new Harness();
        h.Source.ContentGate();
        using var cts = new CancellationTokenSource();

        var load = h.Vm.LoadAsync(cts.Token);
        cts.Cancel();
        await load;

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Unreachable);
    }

    [Test]
    public async Task A_cancelled_reload_keeps_the_page_already_shown() {
        var h = new Harness();
        h.Source.EnqueueContent(new PageContentRead.Found(Page(), 3, "<p>v3</p>"));
        await h.Vm.LoadAsync(CancellationToken.None);
        h.Source.ContentGate();
        using var cts = new CancellationTokenSource();

        var load = h.Vm.LoadAsync(cts.Token);
        cts.Cancel();
        await load;

        await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Ready);
        await Assert.That(h.Vm.Html).Contains("v3");
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public async Task A_failing_reload_lands_in_unreachable() {
        await RunOnUiAsync(async () => {
            var h = new Harness();
            h.Source.ContentGate().SetException(new InvalidOperationException("boom"));

            await h.Vm.ReloadCommand.Execute();

            await Assert.That(h.Vm.State).IsEqualTo(PageViewerState.Unreachable);
        });
    }
}
