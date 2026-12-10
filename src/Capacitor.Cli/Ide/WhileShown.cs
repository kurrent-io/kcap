using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Ide;

/// <summary>The daemon denies a prompt itself while no UI listens for it, so the local lane listens only while an agent is
/// shown: until one is, and once none is, the daemon's own fallback applies. A prompt already pending when the last agent goes
/// still needs an answer; closing the listener does not settle it.</summary>
internal static class WhileShown {
    /// <param name="shown">Whether an agent is shown, replaying the current answer on subscribe.</param>
    /// <returns>The daemon's events from when an agent is shown until none is, ending normally then, so the caller's retry
    /// waits here again.</returns>
    public static async IAsyncEnumerable<PermissionStreamEvent> PermissionEventsAsync(
            IObservable<bool> shown, Func<CancellationToken, IAsyncEnumerable<PermissionStreamEvent>> subscribe,
            [EnumeratorCancellation] CancellationToken ct) {
        await shown.FirstAsync(showing => showing).ToTask(ct);

        using var hidden = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watch = shown.FirstAsync(showing => !showing).Subscribe(_ => hidden.Cancel(), _ => hidden.Cancel());
        await using var events = subscribe(hidden.Token).GetAsyncEnumerator(hidden.Token);
        while (true) {
            bool next;
            try {
                next = await events.MoveNextAsync();
            } catch (OperationCanceledException) when (hidden.IsCancellationRequested && !ct.IsCancellationRequested) {
                yield break;
            }

            if (!next) yield break;

            yield return events.Current;
        }
    }
}
