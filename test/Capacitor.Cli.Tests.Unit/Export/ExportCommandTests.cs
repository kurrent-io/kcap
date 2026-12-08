using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Tests.Unit.Export;

public class ExportCommandTests {
    [Test]
    public async Task Root_scope_is_written_and_invalid_scope_never_reads() {
        using var temp = new TempDir();
        var destination = temp.PathTo("root.json");
        var api = new FakeApi();
        var code = await new ExportCommand(api).Handle(["export", "s", "--format", "atif", "--output", destination, "--scope", "root"]);
        await Assert.That(code).IsEqualTo(0);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(destination))!;
        await Assert.That(document["extra"]!["kcap"]!["export_scope"]!.GetValue<string>()).IsEqualTo("root");
        var invalidApi = new FakeApi();
        var invalid = await new ExportCommand(invalidApi).Handle(["export", "s", "--format", "atif", "--output", destination, "--scope", "partial"]);
        await Assert.That(invalid).IsEqualTo(1);
        await Assert.That(invalidApi.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task Writes_complete_redacted_document_for_opaque_vendor_id() {
        using var temp = new TempDir();
        var destination = temp.PathTo("trajectory.json");
        var values = temp.CreateFile("values.txt", "Alice Example\n");
        var api = new FakeApi();
        var code = await new ExportCommand(api).Handle(["export", "sess-opaque", "--format", "atif", "--output", destination, "--redact-values", values]);
        await Assert.That(code).IsEqualTo(0);
        var text = await File.ReadAllTextAsync(destination);
        await Assert.That(text.Contains("Alice Example", StringComparison.Ordinal)).IsFalse();
        await Assert.That(JsonNode.Parse(text)!["session_id"]!.GetValue<string>()).IsEqualTo("sess-opaque");
    }

    [Test]
    [NotInParallel]
    public async Task Existing_file_is_named_in_the_refusal_and_preserved_without_contacting_server() {
        using var temp = new TempDir();
        using var errors = ConsoleOutput.StartErrorCapture();
        var destination = temp.CreateFile("existing.json", "original");
        var api = new FakeApi();
        var code = await new ExportCommand(api).Handle(["export", "s", "--format", "atif", "--output", destination]);
        await Assert.That(code).IsEqualTo(1);
        await Assert.That(errors.GetCapturedError()).Contains(destination);
        await Assert.That(errors.GetCapturedError()).Contains("already exists");
        await Assert.That(await File.ReadAllTextAsync(destination)).IsEqualTo("original");
        await Assert.That(api.Reads).IsEqualTo(0);
    }

    [Test]
    public async Task Failed_read_leaves_no_output() {
        using var temp = new TempDir();
        var destination = temp.PathTo("trajectory.json");
        var code = await new ExportCommand(new FakeApi { Fail = true }).Handle(["export", "s", "--format", "atif", "--output", destination]);
        await Assert.That(code).IsEqualTo(1);
        await Assert.That(File.Exists(destination)).IsFalse();
        await Assert.That(Directory.GetFiles(temp.Path).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Unsupported_format_is_rejected_without_network() {
        var api = new FakeApi();
        var code = await new ExportCommand(api).Handle(["export", "s", "--format", "harbor-task", "--output", "unused"]);
        await Assert.That(code).IsEqualTo(1);
        await Assert.That(api.Reads).IsEqualTo(0);
    }

    [Test]
    [NotInParallel]
    public async Task Unsupported_format_names_atif_as_the_only_one() {
        using var errors = ConsoleOutput.StartErrorCapture();
        var code = await new ExportCommand(new FakeApi()).Handle(["export", "s", "--format", "json", "--output", "unused"]);
        await Assert.That(code).IsEqualTo(1);
        await Assert.That(errors.GetCapturedError()).Contains("'json'");
        await Assert.That(errors.GetCapturedError()).Contains("writes only atif");
    }

    [Test]
    [NotInParallel]
    public async Task Unsupported_format_is_echoed_without_control_characters() {
        using var errors = ConsoleOutput.StartErrorCapture();
        var code = await new ExportCommand(new FakeApi()).Handle(["export", "s", "--format", "json\u001b[2J", "--output", "unused"]);
        await Assert.That(code).IsEqualTo(1);
        await Assert.That(errors.GetCapturedError()).DoesNotContain("\u001b");
        await Assert.That(errors.GetCapturedError()).Contains("Unsupported format 'json[2J'");
    }

    [Test]
    [NotInParallel]
    public async Task Reports_how_many_supplied_values_were_replaced() {
        using var temp = new TempDir();
        using var output = ConsoleOutput.StartCapture();
        var values = temp.CreateFile("values.txt", "Alice Example\n");
        var code = await new ExportCommand(new FakeApi())
            .Handle(["export", "s", "--format", "atif", "--output", temp.PathTo("trajectory.json"), "--redact-values", values]);
        await Assert.That(code).IsEqualTo(0);
        await Assert.That(output.GetCapturedOutput()).Contains("replaced 1 occurrence");
    }

    [Test]
    [NotInParallel]
    public async Task Successful_export_without_a_value_list_reports_no_replacement_count() {
        using var temp = new TempDir();
        using var output = ConsoleOutput.StartCapture();
        var code = await new ExportCommand(new FakeApi())
            .Handle(["export", "s", "--format", "atif", "--output", temp.PathTo("trajectory.json")]);
        await Assert.That(code).IsEqualTo(0);
        await Assert.That(output.GetCapturedOutput()).DoesNotContain("replaced");
    }

    sealed class FakeApi : ITrajectoryApi {
        public bool Fail { get; init; }
        public int Reads { get; private set; }
        public Task<JsonObject> GetSessionAsync(string sessionId, CancellationToken ct = default) {
            Reads++;
            return Task.FromResult(new JsonObject { ["session_id"] = sessionId });
        }
        public Task<JsonArray> GetEventsAsync(string sessionId, string? agentId = null, CancellationToken ct = default) => Fail
            ? throw new CapacitorApiException(404, "Session not found")
            : Task.FromResult((JsonArray)JsonNode.Parse("""[{"event_type":"UserMessageReceived","payload":{"content":"Alice Example"}}]""")!);
    }
}
