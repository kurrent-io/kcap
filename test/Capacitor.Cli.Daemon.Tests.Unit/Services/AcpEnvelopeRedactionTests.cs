using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Recording.Capture;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class AcpEnvelopeRedactionTests {
    const string Token = "ghp_0123456789abcdefghij";

    static RedactionBudget Generous => new(TimeProvider.System);

    [Test]
    public async Task Tool_result_is_redacted_before_it_leaves_the_daemon() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"remote https://x:{Token}@example.com" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope, Generous);

        await Assert.That(redacted!.Value.ToolResult).DoesNotContain(Token);
    }

    [Test]
    public async Task Tool_input_stays_valid_JSON_with_its_secret_removed() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolCall, ToolInputJson = $$"""{"command":"git push {{Token}}"}""" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope, Generous);

        await Assert.That(redacted!.Value.ToolInputJson).DoesNotContain(Token);
        using var doc = JsonDocument.Parse(redacted.Value.ToolInputJson!);
        await Assert.That(doc.RootElement.TryGetProperty("command", out _)).IsTrue();
    }

    [Test]
    public async Task Clean_envelope_passes_through_unchanged() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.AssistantText, Seq = 7, Text = "nothing to see" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope, Generous);

        await Assert.That(redacted!.Value).IsEqualTo(envelope);
    }

    [Test]
    public async Task Spent_budget_holds_the_envelope_rather_than_sending_it_raw() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"out {Token}" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope, new RedactionBudget(TimeProvider.System, TimeSpan.Zero));

        await Assert.That(redacted).IsNull();
    }

    [Test]
    public async Task Forwarder_sends_the_redacted_envelope_and_never_the_raw_one() {
        var channel = Channel.CreateUnbounded<AcpEventEnvelope>();
        channel.Writer.TryWrite(new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"read .env: {Token}" });
        channel.Writer.Complete();

        var sent = new List<AcpEventEnvelope>();
        Task<AcpBatchAck> Send(AcpEventEnvelope[] batch, CancellationToken _) {
            sent.AddRange(batch);
            return Task.FromResult(new AcpBatchAck(batch[^1].Seq, batch[^1].Seq));
        }

        var forwarder = new AcpTranscriptForwarder(
            Send,
            new AcpEventEnvelope { Kind = AcpEventKind.SessionStarted, RawSessionId = "sess-1" },
            channel.Reader,
            NullLogger.Instance,
            TimeProvider.System);

        await forwarder.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(sent.Count).IsEqualTo(2);
        await Assert.That(sent[1].ToolResult).DoesNotContain(Token);
    }
}
