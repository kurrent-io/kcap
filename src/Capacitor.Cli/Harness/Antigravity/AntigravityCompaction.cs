using System.Globalization;
using System.Text.Json;

namespace Capacitor.Cli.Harness.Antigravity;

/// <summary>
/// The compactions an Antigravity conversation has been through, read from its transcript. A compaction writes a
/// <c>CHECKPOINT</c> step holding the summary the conversation continues from, and drops whatever a hook had injected
/// before it. No hook event or payload field reports one.
/// </summary>
static class AntigravityCompaction {
    /// <summary>
    /// Finds the step index of the transcript's latest compaction, null when it has none or does not exist yet.
    /// False when the transcript could not be read, which says nothing about its compactions.
    /// </summary>
    public static bool TryFindLatest(string transcriptPath, out string? compaction) {
        compaction = null;

        try {
            using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            while (reader.ReadLine() is { } line) {
                // A step whose text merely quotes a checkpoint carries it escaped, so it rarely gets this far.
                if (line.Contains("\"CHECKPOINT\"", StringComparison.Ordinal) && CheckpointStepIndex(line) is { } index) compaction = index;
            }

            return true;
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
            compaction = null;

            return false;
        }
    }

    static string? CheckpointStepIndex(string line) {
        try {
            using var step = JsonDocument.Parse(line);
            var       root = step.RootElement;

            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("CHECKPOINT")
                && root.TryGetProperty("step_index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt64(out var value)
                    ? value.ToString(CultureInfo.InvariantCulture)
                    : null;
        } catch (JsonException) {
            return null; // a line still being written
        }
    }
}
