using System.Reactive;
using System.Reactive.Linq;
using Capacitor.App.Services;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// A participant's own session, shown in place of the chat until Back: its rows only, no composer, no cards.
public sealed class LinkedSessionPaneViewModel : ReactiveObject {
    public const string Notice = "This agent's own session · read-only here";

    public LinkedSessionPaneViewModel(string sessionId, string title, string vendor, Func<string, IPagedTranscriptFeed> openSession,
            IUrlOpener opener, TimeProvider time, IPermissionService permissions, Action back) {
        Title = title;
        var session = Observable.Return(new ChatSessionInfo("Idle", "", vendor, null, null, null, false, Notice, sessionId));
        // Its own agent key keeps the workspace's pending cards, which are keyed by the workspace's agent, out of this pane.
        Chat = new ChatTabViewModel(
            $"{sessionId}/linked", AgentOrigin.Remote, session, Observable.Return<string[]?>(null), new ReadOnlyChatInput(),
            new NoAttachmentUploader(), key => openSession(key), opener, time, permissions, new SessionRuns(time)) { Reclaimer = HeapReclaimer.Shared };
        BackCommand = ReactiveCommand.Create(back);
    }

    public string Title { get; }
    public ChatTabViewModel Chat { get; }
    public ReactiveCommand<Unit, Unit> BackCommand { get; }

    public Task TeardownAsync() {
        BackCommand.Dispose();
        return Chat.TeardownAsync();
    }
}
