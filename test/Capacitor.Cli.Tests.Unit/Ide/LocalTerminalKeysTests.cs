using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;

namespace Capacitor.Cli.Tests.Unit.Ide;

/// <summary>A key pressed in a local agent's terminal through a real attach: written once, then let go of.</summary>
public class LocalTerminalKeysTests {
    const string AgentId = "a1";

    static readonly byte[] Escape = [0x1b];

    [Test]
    public async Task A_key_is_written_and_the_attach_let_go_without_resizing_the_terminal() {
        using var tmp = new TempDir("sock");
        await using var server = new ScriptedAttachServer(tmp.GetResolvedPath("s.sock"));

        var press = LocalTerminalKeys.PressAsync(server.Path, AgentId, Escape, TimeProvider.System, CancellationToken.None);
        await server.AcceptAndPumpInboundAsync();
        await server.FirstFrame.Task.WithinDeadlineAsync("the opening Attach frame");
        await server.SendAttachedAsync(AgentId, []);

        await Assert.That(await press.WithinDeadlineAsync("the press")).IsNull();
        await server.WaitForReceivedAsync(FrameType.Detach);
        var received = server.SnapshotReceived();
        await Assert.That(received.Single(f => f.Type == FrameType.Stdin).Bytes).IsEquivalentTo(Escape);
        await Assert.That(received.Any(f => f.Type == FrameType.Resize)).IsFalse();
    }

    [Test]
    public async Task A_read_only_attach_takes_no_key() {
        using var tmp = new TempDir("sock");
        await using var server = new ScriptedAttachServer(tmp.GetResolvedPath("s.sock"));

        var press = LocalTerminalKeys.PressAsync(server.Path, AgentId, Escape, TimeProvider.System, CancellationToken.None);
        await server.AcceptAndPumpInboundAsync();
        await server.FirstFrame.Task.WithinDeadlineAsync("the opening Attach frame");
        await server.SendAttachedReadOnlyAsync(AgentId, "held by the desktop app", []);

        await Assert.That(await press.WithinDeadlineAsync("the press")).IsEqualTo("read_only");
        // The daemon stops reading at Detach. Windows AF_UNIX can leave a subsequent EOF read pending.
        await server.WaitForReceivedAsync(FrameType.Detach);
        await Assert.That(server.SnapshotReceived().Any(f => f.Type == FrameType.Stdin)).IsFalse();
    }

    [Test]
    public async Task An_agent_that_exited_before_the_attach_is_not_running() {
        using var tmp = new TempDir("sock");
        await using var server = new ScriptedAttachServer(tmp.GetResolvedPath("s.sock"));

        var press = LocalTerminalKeys.PressAsync(server.Path, AgentId, Escape, TimeProvider.System, CancellationToken.None);
        await server.AcceptAndPumpInboundAsync();
        await server.FirstFrame.Task.WithinDeadlineAsync("the opening Attach frame");
        await server.SendExitedAsync(0);

        await Assert.That(await press.WithinDeadlineAsync("the press")).IsEqualTo("not_running");
    }

    [Test]
    public async Task No_daemon_fails_the_attach() {
        using var tmp = new TempDir("sock");

        var press = LocalTerminalKeys.PressAsync(tmp.GetResolvedPath("nobody.sock"), AgentId, Escape, TimeProvider.System, CancellationToken.None);

        await Assert.That(await press.WithinDeadlineAsync("the press")).IsEqualTo("failed");
    }
}
