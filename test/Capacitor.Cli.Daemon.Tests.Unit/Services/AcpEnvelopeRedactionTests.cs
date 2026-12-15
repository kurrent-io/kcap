using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class AcpEnvelopeRedactionTests {
    const string Token = "ghp_0123456789abcdefghij";

    [Test]
    public async Task Tool_result_is_redacted_before_it_leaves_the_daemon() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"remote https://x:{Token}@example.com" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope);

        await Assert.That(redacted.ToolResult).DoesNotContain(Token);
    }

    [Test]
    public async Task Tool_input_stays_valid_JSON_with_its_secret_removed() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolCall, ToolInputJson = $$"""{"command":"git push {{Token}}"}""" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope);

        await Assert.That(redacted.ToolInputJson).DoesNotContain(Token);
        using var doc = JsonDocument.Parse(redacted.ToolInputJson!);
        await Assert.That(doc.RootElement.TryGetProperty("command", out _)).IsTrue();
    }

    [Test]
    public async Task Clean_envelope_passes_through_unchanged() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.AssistantText, Seq = 7, Text = "nothing to see" };

        var redacted = AcpEnvelopeRedaction.Redact(envelope);

        await Assert.That(redacted).IsEqualTo(envelope);
    }

    [Test]
    public async Task Oversized_field_is_replaced_by_the_marker_rather_than_sent_raw() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = new string('x', 4 * 1024 * 1024 + 1) };

        var redacted = AcpEnvelopeRedaction.Redact(envelope);

        await Assert.That(redacted.ToolResult).IsEqualTo(SecretRedactor.RedactedMarker);
    }

    [Test]
    public async Task A_field_that_runs_out_of_budget_leaves_the_envelope_for_a_retry() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"token {Token}" };

        var redacted = AcpEnvelopeRedaction.TryRedact(envelope, new RedactionBudget(TimeProvider.System, TimeSpan.Zero));

        await Assert.That(redacted).IsNull();
    }

    /// <summary>The forwarder redacts only the envelope it builds itself, so this pins the path a runtime's
    /// envelope takes: through the stage, then the forwarder.</summary>
    [Test]
    public async Task The_server_receives_the_redacted_envelope_and_never_the_raw_one() {
        var channel = Channel.CreateUnbounded<AcpEventEnvelope>();
        channel.Writer.TryWrite(new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"read .env: {Token}" });
        channel.Writer.Complete();
        var stage = new TranscriptRedactionStage(channel.Reader, lossless: false, journal: null, NullLogger.Instance, TimeProvider.System);

        var sent = new List<AcpEventEnvelope>();
        Task<AcpBatchAck> Send(AcpEventEnvelope[] batch, CancellationToken _) {
            sent.AddRange(batch);
            return Task.FromResult(new AcpBatchAck(batch[^1].Seq, batch[^1].Seq));
        }

        var forwarder = new AcpTranscriptForwarder(
            Send,
            new AcpEventEnvelope { Kind = AcpEventKind.SessionStarted, RawSessionId = "sess-1", RepoRemoteUrl = $"https://x:{Token}@example.com/r.git" },
            stage.Envelopes,
            NullLogger.Instance,
            TimeProvider.System);

        await forwarder.RunAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(sent.Count).IsEqualTo(2);
        await Assert.That(sent[0].RepoRemoteUrl).DoesNotContain(Token);
        await Assert.That(sent[1].ToolResult).DoesNotContain(Token);
    }
}
