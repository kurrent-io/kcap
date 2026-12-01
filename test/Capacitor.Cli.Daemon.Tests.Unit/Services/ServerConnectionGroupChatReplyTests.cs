using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Daemon.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A reply goes to the hub's PostGroupChatReply as one request record, is retried across a dropped connection, and a
/// server refusal is not retried.
public class ServerConnectionGroupChatReplyTests {
    static readonly GroupChatReplyRequest Request = new("agent-g1", Guid.Parse("6f1c2b4e-0a7d-4d55-9a3e-1c2d3e4f5a6b"), "x");

    sealed class TestServerConnection(params Exception[] failures) : ServerConnection(
        new DaemonConfig { Name = "test", ServerUrl = "http://127.0.0.1:1" },
        new FixedCredentialSource(),
        NullLoggerFactory.Instance,
        NullLogger<ServerConnection>.Instance,
        TimeProvider.System) {
        public static readonly GroupChatReplyResponse Accepted = new(GroupChatReplyOutcomes.Accepted, null);

        public List<GroupChatReplyRequest> Invocations { get; } = [];

        internal override bool IsReady => true;

        internal override Task<GroupChatReplyResponse> InvokePostGroupChatReplyRawAsync(GroupChatReplyRequest request, CancellationToken ct) {
            Invocations.Add(request);
            return Invocations.Count <= failures.Length
                ? Task.FromException<GroupChatReplyResponse>(failures[Invocations.Count - 1])
                : Task.FromResult(Accepted);
        }
    }

    [Test]
    public async Task The_hub_method_is_PostGroupChatReply() =>
        await Assert.That(ServerConnection.PostGroupChatReplyMethod).IsEqualTo("PostGroupChatReply");

    [Test]
    public async Task The_request_is_forwarded_as_is_and_the_answer_returned() {
        var conn = new TestServerConnection();

        await Assert.That(await conn.PostGroupChatReplyAsync(Request, CancellationToken.None)).IsEqualTo(TestServerConnection.Accepted);
        await Assert.That(conn.Invocations.Single()).IsEqualTo(Request);
    }

    [Test]
    public async Task A_dropped_connection_is_retried() {
        var conn = new TestServerConnection(new InvalidOperationException("The connection is not active"));

        await Assert.That(await conn.PostGroupChatReplyAsync(Request, CancellationToken.None)).IsEqualTo(TestServerConnection.Accepted);
        await Assert.That(conn.Invocations).Count().IsEqualTo(2);
    }

    [Test]
    public async Task A_hub_exception_is_not_retried() {
        var conn = new TestServerConnection(new HubException("Method does not exist."));

        await Assert.That(async () => await conn.PostGroupChatReplyAsync(Request, CancellationToken.None)).Throws<HubException>();
        await Assert.That(conn.Invocations).Count().IsEqualTo(1);
    }
}
