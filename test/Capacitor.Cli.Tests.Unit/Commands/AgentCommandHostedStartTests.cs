using System.Text;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary><c>kcap agent start</c> for a vendor that has no terminal to attach.</summary>
public class AgentCommandHostedStartTests {
    const string DaemonName = "hosted";
    const string AgentId    = "0123456789abcdef0123456789abcdef";

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempConfigRoot]  public required TempConfigRoot  Config  { get; init; }
    [TempHome]        public required TempHome        Home    { get; init; }

    readonly StringBuilder _out   = new();
    readonly StringBuilder _error = new();

    /// <summary>Runs the start against a daemon that answers the hello with <paramref name="capabilities"/>, then
    /// <paramref name="reply"/>. The first connection is the reachability check, which hangs up without a frame.</summary>
    async Task<(int Exit, FrameType?[] Sent)> StartAsync(string[] capabilities, LocalFrame? reply, params string[] args) {
        Skip.When(OperatingSystem.IsWindows(), "the control socket is a unix socket");
        var hello  = FakeControlSocket.HelloReply(DaemonName, capabilities);
        var daemon = FakeControlSocket.AnswerInOrder(Daemons.Store, DaemonName, reply is null ? [null, hello] : [null, hello, reply]);
        await using var stdout = new StringWriter(_out);
        await using var stderr = new StringWriter(_error);

        var exit = await new AgentCommand(
                Daemons.Store, AccountStore.Beside(Daemons.Store), Config.Root, Resolutions.None(Config.Root), Home, TestHarnesses.All(),
                TestBinaries.None, new WorkingDirectory(Daemons.Root), TimeProvider.System, new StandardStreams(stdout, stderr, TextReader.Null))
            .HandleAsync(["agent", "start", "kiro", "--daemon", DaemonName, .. args], "https://kcap.example");

        return (exit, [.. (await daemon.WaitAsync(TimeSpan.FromSeconds(30))).Select(f => f?.Type)]);
    }

    [Test]
    [Arguments("--worktree")]
    [Arguments("--detach")]
    public async Task The_daemons_text_is_printed_and_nothing_attaches(string flag) {
        var started = FrameCodec.Attached(AgentId, Encoding.UTF8.GetBytes($"Started agent {AgentId}\r\nhttps://kcap.example/agents/{AgentId}\r\n"));

        var (exit, _) = await StartAsync([HostedStartWire.Capability], started, flag);

        await Assert.That(exit).IsEqualTo(0).Because(_error.ToString());
        await Assert.That(_out.ToString().ReplaceLineEndings("\n")).IsEqualTo($"Started agent {AgentId}\nhttps://kcap.example/agents/{AgentId}\n");
    }

    [Test]
    public async Task A_refused_start_fails_with_the_daemons_words() {
        var (exit, _) = await StartAsync([HostedStartWire.Capability], LocalFrame.Error("Could not start kiro: kiro is not signed in"));

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(_error.ToString()).Contains("kcap: Could not start kiro: kiro is not signed in");
    }

    [Test]
    public async Task An_older_daemon_is_named_as_the_reason_and_is_sent_no_start() {
        var (exit, sent) = await StartAsync(["status/1"], reply: null);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(_error.ToString()).Contains("starts only claude and codex").And.Contains($"kcap daemon restart --name {DaemonName}");
        await Assert.That(sent).IsEquivalentTo(new FrameType?[] { null, FrameType.Hello });
    }
}
