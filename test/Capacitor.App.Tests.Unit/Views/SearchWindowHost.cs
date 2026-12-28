using System.Reactive.Concurrency;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Capacitor.App.ViewModels;
using Capacitor.App.Views;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.Views;

/// A shown MainWindow with a rail and a search page whose requests are recorded and answered with
/// Response. The debounce and the page's own scheduling run on Scheduler.
sealed class SearchWindowHost : IDisposable {
    public FakeDaemonClientService Service { get; } = new();
    public FakeAgentDirectory Directory { get; } = new();
    public FakeServerSessionsService Sessions { get; } = new();
    public HistoricalScheduler Scheduler { get; } = new();
    public List<SearchRequest> Requests { get; } = [];
    public SearchResponseDto Response { get; set; } = new();
    public ServerReadOutcome Outcome { get; set; } = ServerReadOutcome.Ok;
    public Func<SearchRequest, CancellationToken, Task<SearchFetch>>? Fetch { get; set; }
    public System.Reactive.Subjects.BehaviorSubject<ServerLaneStatus> Lane { get; }
    public SessionRailViewModel Rail { get; }
    public MainWindowViewModel Vm { get; }
    public MainWindow Window { get; }
    public int SignIns { get; private set; }

    public SearchWindowHost(bool signedOut = false, Func<string, WorkspaceViewModel>? workspaceFactory = null, Action<string>? openLocal = null) {
        Lane = new(new ServerLaneStatus(signedOut ? ServerLaneState.SignedOut : ServerLaneState.Connected));
        Rail = new SessionRailViewModel(Directory, openLocal ?? (_ => { }), _ => { }, TimeProvider.System, sessions: Sessions);
        Vm = new MainWindowViewModel(
            Service, CancellationToken.None, TestActivity.New(), TimeProvider.System,
            workspaceFactory: workspaceFactory, rail: Rail,
            laneStatus: Lane,
            requestSignIn: () => SignIns++,
            searchFactory: open => new SessionSearchViewModel(
                (request, ct) => {
                    Requests.Add(request);
                    if (Fetch is { } fetch) return fetch(request, ct);
                    return Task.FromResult(new SearchFetch(Outcome, Outcome == ServerReadOutcome.Ok ? Response : null));
                },
                Sessions.Identity, Observable.Never<string>(), new FakeTimeProvider(), Scheduler, open,
                sidebar: () => Rail.Groups.SelectMany(group => group.Sessions), viewerUserId: Sessions.ViewerUserId),
            sessions: Sessions);
        Window = new MainWindow { DataContext = Vm };
        Window.Show();
        Settle();
    }

    public void Settle() {
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    /// Pointer input is routed by hit-testing the rendered scene, which headless only refreshes when its render timer
    /// ticks; Windows sometimes needs a second tick before a freshly built row is in it.
    public void Present() {
        Settle();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
    }

    /// Past the debounce, and the answer applied.
    public void SettleSearch() {
        Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(151));
        Settle();
    }

    public T Named<T>(string name) where T : Control =>
        Window.GetLogicalDescendants().OfType<T>().Single(c => c.Name == name);

    public IInputElement? Focused => Window.FocusManager?.GetFocusedElement();

    public void Dispose() {
        Window.Close();
        Dispatcher.UIThread.RunJobs();
        Vm.CloseWorkspace();
        Vm.Search?.Dispose();
        Rail.Dispose();
        Sessions.Dispose();
        Directory.Dispose();
    }
}
