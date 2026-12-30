using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Models.Transcripts.Harness.Grok;

namespace Capacitor.Cli.Recording.Harness.Grok;

public sealed class GrokLiveTranscript {
    string? _input;
    (long Length, DateTime Written)? _synced;

    public static string PathFor(ConfigRoot config, Guid sessionId) => config.Path("grok", $"{sessionId:N}.jsonl");

    public static string? Select(ConfigRoot config, GrokPaths paths, Guid sessionId, string? legacy) {
        var copy = PathFor(config, sessionId);
        if (File.Exists(copy)) return copy;
        // An established source keeps its line cursor, even when both Grok stores exist.
        if (legacy is not null && !IsLegacy(legacy)) legacy = null;
        if (legacy is not null && File.Exists(legacy)) return legacy;
        return paths.HasUnifiedSession(sessionId) ? copy : legacy;
    }

    public static bool IsLegacy(string path) => Path.GetFileName(path).Equals("updates.jsonl", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> RefreshFinalAsync(GrokPaths paths, Guid sessionId, string output, TimeProvider time, CancellationToken ct) {
        string? input;
        try { input = paths.UnifiedTranscript(sessionId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (input is null) return true;
        var complete = await TranscriptReader.WaitForFinalLineCompletionAsync(input, time, ct: ct);
        Refresh(paths, sessionId, output);
        return complete;
    }

    public void Refresh(GrokPaths paths, Guid sessionId, string output) {
        try {
            if (_input is null || !File.Exists(_input)) {
                _input = paths.UnifiedTranscript(sessionId);
                _synced = null;
            }
            if (_input is null) return;

            var file = new FileInfo(_input);
            var signature = (file.Length, file.LastWriteTimeUtc);
            if (signature == _synced && File.Exists(output)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var stream = new FileStream(output, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            TrimIncompleteTail(stream);

            var written = new HashSet<string>(StringComparer.Ordinal);
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true)) {
                while (reader.ReadLine() is { } line) written.Add(line);
            }

            // The server resumes by line number. Keep the existing prefix even if Grok replaces its file.
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" }) {
                var lineNumber = 0;
                var id = sessionId.ToString("D");
                foreach (var line in File.ReadLinesShared(_input)) {
                    foreach (var row in GrokUnifiedTranscriptRows.Convert(line, lineNumber++, id)) {
                        if (written.Add(row)) writer.WriteLine(row);
                    }
                }
            }

            _synced = signature;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static void TrimIncompleteTail(FileStream stream) {
        var end = stream.Length;
        while (end > 0) {
            stream.Position = end - 1;
            if (stream.ReadByte() == '\n') break;
            end--;
        }
        if (end != stream.Length) stream.SetLength(end);
        stream.Position = 0;
    }
}
