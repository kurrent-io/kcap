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

    static AcpEventEnvelope Redact(AcpEventEnvelope envelope) => AcpEnvelopeRedaction.TryRedact(envelope, RedactionBudget.Unlimited)!.Value;

    [Test]
    public async Task Tool_result_is_redacted_before_it_leaves_the_daemon() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"remote https://x:{Token}@example.com" };

        await Assert.That(Redact(envelope).ToolResult).DoesNotContain(Token);
    }

    [Test]
    public async Task Tool_input_stays_valid_JSON_with_its_secret_removed() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolCall, ToolInputJson = $$"""{"command":"git push {{Token}}"}""" };

        var redacted = Redact(envelope);

        await Assert.That(redacted.ToolInputJson).DoesNotContain(Token);
        using var doc = JsonDocument.Parse(redacted.ToolInputJson!);
        await Assert.That(doc.RootElement.TryGetProperty("command", out _)).IsTrue();
    }

    [Test]
    public async Task Clean_envelope_passes_through_unchanged() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.AssistantText, Seq = 7, Text = "nothing to see — ünïcode" };

        await Assert.That(Redact(envelope)).IsEqualTo(envelope);
    }

    [Test]
    public async Task Oversized_field_is_replaced_by_the_marker_rather_than_sent_raw() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = new string('x', 4 * 1024 * 1024 + 1) };

        await Assert.That(Redact(envelope).ToolResult).IsEqualTo(SecretRedactor.RedactedMarker);
    }

    [Test]
    public async Task A_field_that_runs_out_of_budget_leaves_the_envelope_for_a_retry() {
        var envelope = new AcpEventEnvelope { Kind = AcpEventKind.ToolResult, ToolResult = $"token {Token}" };

        var redacted = AcpEnvelopeRedaction.TryRedact(envelope, new RedactionBudget(TimeProvider.System, TimeSpan.Zero));

        await Assert.That(redacted).IsNull();
    }

    /// <summary>A string field added to the envelope fails here until it is either redacted or exempted with a
    /// reason, so free text cannot reach the server by being new.</summary>
    [Test]
    public async Task Every_string_field_of_the_envelope_is_either_redacted_or_exempt() {
        string[] redacted = [nameof(AcpEventEnvelope.Text), nameof(AcpEventEnvelope.ToolResult), nameof(AcpEventEnvelope.ToolInputJson)];
        string[] exempt = [
            // Identifiers and codes the daemon or the vendor protocol assigns.
            nameof(AcpEventEnvelope.Kind), nameof(AcpEventEnvelope.ToolCallId), nameof(AcpEventEnvelope.ToolName),
            nameof(AcpEventEnvelope.ToolKind), nameof(AcpEventEnvelope.Model), nameof(AcpEventEnvelope.RawSessionId),
            nameof(AcpEventEnvelope.SessionMode), nameof(AcpEventEnvelope.EndReason), nameof(AcpEventEnvelope.TimestampIso),
            nameof(AcpEventEnvelope.ItemId), nameof(AcpEventEnvelope.AgentId), nameof(AcpEventEnvelope.AgentType),
            nameof(AcpEventEnvelope.TurnId),
            // The session's place on disk and in git; the remote URL is stripped of credentials where it is read.
            nameof(AcpEventEnvelope.Cwd), nameof(AcpEventEnvelope.RepoOwner), nameof(AcpEventEnvelope.RepoName),
            nameof(AcpEventEnvelope.RepoRemoteUrl), nameof(AcpEventEnvelope.RepoBranch),
            // Where the session ran: the machine id, the daemon's registered name the server already holds, the account id and the vendor's config folder.
            nameof(AcpEventEnvelope.RecordingMachineId), nameof(AcpEventEnvelope.RecordingDaemonName),
            nameof(AcpEventEnvelope.RecordingAccountId), nameof(AcpEventEnvelope.RecordingConfigDir),
        ];

        var fields = typeof(AcpEventEnvelope).GetProperties().Where(p => p.PropertyType == typeof(string)).Select(p => p.Name);

        await Assert.That(fields.Order()).IsEquivalentTo(redacted.Concat(exempt).Order());
    }

    /// <summary>The forwarder sends what it reads, so this pins the path a runtime's envelope takes: through the
    /// stage, then the forwarder.</summary>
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
            new AcpEventEnvelope { Kind = AcpEventKind.SessionStarted, RawSessionId = "sess-1" },
            stage.Envelopes,
            NullLogger.Instance,
            TimeProvider.System);

        await forwarder.RunAsync(CancellationToken.None).WithinDeadlineAsync("the forwarder to send everything");

        await Assert.That(sent.Count).IsEqualTo(2);
        await Assert.That(sent[1].ToolResult).DoesNotContain(Token);
    }
}
