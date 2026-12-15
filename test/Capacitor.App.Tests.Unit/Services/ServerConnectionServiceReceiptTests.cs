using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;

namespace Capacitor.App.Tests.Unit.Services;

/// <summary>The receipted send read off a real hub, in the server's snake_case.</summary>
[NotInParallel(nameof(HubTestHost))]
public class ServerConnectionServiceReceiptTests {
    static readonly Guid HeldId = Guid.Parse("3c1d6a2e-8b4f-4e0a-9a7b-5d2c1e0f9a8b");

    static async Task<ServerConnectionService> ConnectedAsync(HubTestHost host) {
        var lane = new ServerConnectionService(TimeProvider.System, host.Url, () => Task.FromResult<string?>(null));
        lane.Start();
        await lane.Status.Where(s => s.State == ServerLaneState.Connected).Take(1).ToTask().WaitAsync(TimeSpan.FromSeconds(30));
        return lane;
    }

    [Test]
    public async Task A_held_message_comes_back_with_its_id() {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.ReceiptHandler = () => new { Outcome = "held", DispatchId = HeldId };
        await using var lane = await ConnectedAsync(host);

        var (outcome, receipt) = await lane.SendUserInputWithReceiptAsync("a1", "hi", CancellationToken.None);

        await Assert.That(outcome.Result).IsEqualTo(HubCallResult.Ok);
        await Assert.That(receipt!.Outcome).IsEqualTo("held");
        await Assert.That(receipt.DispatchId).IsEqualTo(HeldId);
        await Assert.That(HubTestHost.UserInputs).IsEquivalentTo([("a1", "hi")]);
    }

    /// <summary>The server took the call, so a receipt that cannot be read may stand for text it sent or held.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_receipt_that_cannot_be_read_is_a_failed_call(bool empty) {
        await using var host = await HubTestHost.StartAsync();
        HubTestHost.ReceiptHandler = () => empty ? new { } : "held";
        await using var lane = await ConnectedAsync(host);

        var (outcome, receipt) = await lane.SendUserInputWithReceiptAsync("a1", "hi", CancellationToken.None);

        await Assert.That(outcome.Result).IsEqualTo(HubCallResult.Failed);
        await Assert.That(receipt).IsNull();
    }
}
