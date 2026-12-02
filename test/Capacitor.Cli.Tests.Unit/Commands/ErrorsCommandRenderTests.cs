using System.Text.Json;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class ErrorsCommandRenderTests {
    static ErrorEntry Error(string tool, string message, string? inputJson) =>
        new("s-1", null, null, 7, tool, message, DateTimeOffset.UnixEpoch) {
            ToolInput = inputJson is null ? null : JsonElement.Parse(inputJson),
        };

    [Test]
    public async Task Every_line_of_a_multi_line_error_keeps_the_entrys_indent() {
        var text = ErrorsCommand.Render(Error("Bash", "error CS1002: ; expected\r\n  at Program.cs(3,9)\nBuild FAILED.", null));

        var lines = text.Split(Environment.NewLine);

        await Assert.That(lines).Contains("    error CS1002: ; expected");
        await Assert.That(lines).Contains("      at Program.cs(3,9)");
        await Assert.That(lines).Contains("    Build FAILED.");
    }

    [Test]
    [Arguments("""{"command":"dotnet build"}""", "dotnet build")]
    [Arguments("""{"file_path":"C:\\work\\Program.cs","offset":3}""", @"C:\work\Program.cs")]
    [Arguments("""{"command":["git","status"]}""", "git status")]
    [Arguments("""{"query":"retry policy"}""", "retry policy")]
    public async Task The_failed_calls_target_is_shown(string input, string expected) {
        var text = ErrorsCommand.Render(Error("Tool", "failed", input));

        await Assert.That(text).Contains($"    input: {expected}{Environment.NewLine}");
    }

    [Test]
    public async Task An_input_with_no_named_target_is_shown_whole_on_one_line() {
        await Assert.That(ErrorsCommand.InputSummary(JsonElement.Parse("""{"a":1,"b":"two"}""")))
            .IsEqualTo("""{"a":1,"b":"two"}""");
    }

    [Test]
    [Arguments("""{"command":"curl -H 'Authorization: Bearer abcdef123456' https://api.example.com"}""", "abcdef123456")]
    [Arguments("""{"url":"https://api.example.com/v1?access_token=abcdef123456&page=2"}""", "abcdef123456")]
    [Arguments("""{"api_key":"abcdef123456","region":"eu"}""", "abcdef123456")]
    public async Task A_credential_in_the_input_is_redacted(string input, string secret) {
        var summary = ErrorsCommand.InputSummary(JsonElement.Parse(input));

        await Assert.That(summary).DoesNotContain(secret);
        await Assert.That(summary).Contains("[REDACTED]");
    }

    [Test]
    public async Task A_long_input_is_cut() {
        var summary = ErrorsCommand.InputSummary(JsonElement.Parse($$"""{"command":"{{new string('x', 500)}}"}"""));

        await Assert.That(summary!.Length).IsEqualTo(200);
        await Assert.That(summary).EndsWith("...");
    }

    [Test]
    public async Task A_guid_session_id_with_no_slug_is_labelled_dashed() {
        var error = new ErrorEntry("5eed0002000040008000000000000002", null, null, 7, "Bash", "boom", DateTimeOffset.UnixEpoch);

        await Assert.That(ErrorsCommand.Render(error)).StartsWith("  [5eed0002-0000-4000-8000-000000000002] #7 Bash");
    }

    /// <summary>The slug alone cannot be pasted into <c>claude --resume</c>, so the id stays beside it.</summary>
    [Test]
    public async Task A_slug_labels_the_entry_beside_the_dashed_id() {
        var error = new ErrorEntry("5eed0002000040008000000000000002", "quiet-otter", null, 7, "Bash", "boom", DateTimeOffset.UnixEpoch);

        await Assert.That(ErrorsCommand.Render(error)).StartsWith("  [quiet-otter 5eed0002-0000-4000-8000-000000000002] #7 Bash");
    }

    [Test]
    public async Task No_input_adds_no_input_line() {
        await Assert.That(ErrorsCommand.Render(Error("Bash", "boom", null))).DoesNotContain("input:");
    }
}
