using System.Reactive.Linq;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.ViewModels;

/// The message a local agent is writing, watched while the agent runs and the daemon can send it.
/// Null when no watch is open or the open one ended: whatever it showed is either finished in the
/// transcript by now or never will be.
static class LiveReplyFeed {
    public static IObservable<LiveReply?> Watch(
            string agentId, IObservable<AttachStatus> daemon, IObservable<AgentPresence> presence, ILocalControlOps ops) =>
        Observable.Switch(daemon.Select(s => s.State == AttachState.Connected && s.Capabilities?.Contains(LiveReply.Capability) == true)
            .CombineLatest(presence.Select(p => p.Dto?.Status is "Starting" or "Running"), (capable, running) => capable && running)
            .DistinctUntilChanged()
            .Select(watch => watch
                ? Observable.Create<LiveReply?>(async (observer, ct) => {
                    await foreach (var reply in ops.WatchReplyAsync(agentId, ct)) observer.OnNext(reply);
                    observer.OnNext(null);
                })
                : Observable.Return<LiveReply?>(null)));
}
