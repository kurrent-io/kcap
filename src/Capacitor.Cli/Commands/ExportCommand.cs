using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Export;

namespace Capacitor.Cli.Commands;

internal sealed class ExportCommand(ITrajectoryApi api) {
    internal const string Usage = "Usage: kcap export <session-id> --format atif|openai --output <new-file> [--scope tree|root] [--redact-values <file>]";

    public async Task<int> Handle(string[] args) {
        if (args.Length < 2 || SessionIds.Canonical(args[1]) is not { } id || id.StartsWith('-')) return Invalid();
        string? output = null, format = null, redactFile = null;
        var scope = "tree";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i += 2) {
            if (i + 1 >= args.Length || !seen.Add(args[i])) return Invalid();
            switch (args[i]) {
                case "--format": format = args[i + 1]; break;
                case "--output": output = args[i + 1]; break;
                case "--redact-values": redactFile = args[i + 1]; break;
                case "--scope": scope = args[i + 1]; break;
                default: return Invalid();
            }
        }
        if (format is null) return Invalid();
        if (format is not ("atif" or "openai")) {
            await Console.Error.WriteLineAsync($"Unsupported format '{HttpClientExtensions.StripControlCharacters(format)}'; supported formats are atif and openai.");
            return Invalid();
        }
        if (string.IsNullOrWhiteSpace(output) || scope is not ("tree" or "root")) return Invalid();
        string? temporary = null;
        var replaced = 0;
        string destination;
        try {
            destination = Path.GetFullPath(output);
            if (File.Exists(destination)) throw new IOException($"{destination} already exists; choose a new file.");
            var values = redactFile is null ? [] : (await File.ReadAllLinesAsync(redactFile)).ToArray();
            var trajectory = await new TrajectoryExport(api).ReadAsync(id, includeSubagents: scope == "tree", includeResultEventNumber: format == "openai");
            replaced = TrajectoryExport.Redact(trajectory, values);
            AtifIntegrity.Validate(trajectory);
            var rows = format == "openai" ? OpenAiMessagesExporter.ConvertTree(trajectory) : null;
            temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".kcap-export-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options)) {
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                if (rows is null) {
                    await writer.WriteAsync(trajectory.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                } else {
                    foreach (var row in rows) await writer.WriteLineAsync(row.ToJsonString());
                }
            }
            File.Move(temporary, destination, overwrite: false);
            temporary = null;
        } catch (Exception ex) when (ex is CapacitorApiException or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or RegexMatchTimeoutException) {
            await Console.Error.WriteLineAsync($"Export failed: {ex.Message}");
            return 1;
        } finally {
            if (temporary is not null) File.Delete(temporary);
        }
        // The file is published; a closed stdout must not turn that into a reported failure.
        var report = redactFile is null
            ? ""
            : $" (replaced {replaced} {(replaced == 1 ? "span" : "spans")} of the supplied values)";
        var formatName = format == "atif" ? "ATIF-v1.7" : "OpenAI messages JSONL";
        try {
            await Console.Out.WriteLineAsync($"Exported {formatName} to {destination}{report}");
        } catch (IOException) { }
        return 0;
    }

    static int Invalid() {
        Console.Error.WriteLine(Usage);
        return 1;
    }
}
