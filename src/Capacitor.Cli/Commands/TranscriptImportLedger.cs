using System.Net;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Per-server record of how far each transcript was imported. The server's last-line
/// watermark only counts lines that produced an event, so a transcript ending in lines it ignores reads
/// as unfinished forever; a mark taken at that same watermark says those lines were already sent.
/// A mark applies only while the server still answers the watermark it recorded, so a server that lost
/// or gained lines since falls back to its own watermark. An agent's stream is marked under
/// <c>{session}/{agent}</c>, beside its session.
/// </summary>
internal sealed class TranscriptImportLedger {
    internal const string FileName = "transcript-imports.json";

    /// <summary>The watermark a mark records for a session that exists but holds no transcript line.</summary>
    internal const int NoLines = -1;

    const           int      MaxIdleRounds   = 5;
    static readonly TimeSpan ConfirmBudget   = TimeSpan.FromSeconds(30);
    static readonly TimeSpan ConfirmInterval = TimeSpan.FromSeconds(1);

    readonly ConfigRoot                                                          _config;
    readonly Dictionary<string, Dictionary<string, TranscriptImportMark>>        _marks;
    readonly Dictionary<(string Server, string Stream), TranscriptImportMark>    _pending     = [];
    readonly List<Delivered>                                                     _unconfirmed = [];
    readonly Lock                                                                _gate        = new();

    TranscriptImportLedger(ConfigRoot config, Dictionary<string, Dictionary<string, TranscriptImportMark>> marks) {
        _config = config;
        _marks  = marks;
    }

    public static TranscriptImportLedger Load(ConfigRoot config) => new(config, Read(config, out _) ?? Empty());

    /// <summary>A ledger that only records; <see cref="Save"/> merges into whatever the file holds then.</summary>
    public static TranscriptImportLedger ForRecording(ConfigRoot config) => new(config, Empty());

    /// <summary>The line to resume from when the server's watermark is still the one the mark recorded.</summary>
    public int? ResumeFrom(string server, string sessionId, int watermark, string? agentId = null) =>
        MatchingMark(server, Stream(sessionId, agentId), watermark)?.Lines;

    /// <summary>The watermark the stream's mark recorded. The server held at least that much, whatever it answers now: it
    /// answers no line for a stream its session projection has not caught up with, or one it failed to read.</summary>
    public int? RecordedWatermark(string server, string sessionId, string? agentId = null) {
        lock (_gate) {
            return _marks.TryGetValue(server, out var sessions) && sessions.TryGetValue(Stream(sessionId, agentId), out var mark)
                ? mark.Watermark
                : null;
        }
    }

    /// <summary>Whether a mark says a subagent's delivery finished, stop included, with at least <paramref name="lines"/>
    /// complete lines. Read without asking the server, so a pass over every subagent can pass over those it finished.</summary>
    public bool CoversSubagent(string server, string sessionId, string agentId, int lines) {
        lock (_gate) {
            return _marks.TryGetValue(server, out var sessions)
                && sessions.TryGetValue(Stream(sessionId, agentId), out var mark)
                && mark is { Finished: true } && mark.Lines >= lines;
        }
    }

    static string Stream(string sessionId, string? agentId) => agentId is null ? sessionId : $"{sessionId}/{agentId}";

    public Task<TranscriptImportMark?> MatchFileAsync(string server, string sessionId, int watermark, string path, CancellationToken ct) =>
        FileMarkAsync(MatchingMark(server, sessionId, watermark), path, ct);

    /// <summary>A subagent's mark at whatever watermark it was taken, while its file still begins with the lines the mark
    /// covers. The caller compares that watermark with the server's.</summary>
    public Task<TranscriptImportMark?> SubagentFileMarkAsync(string server, string sessionId, string agentId, string path, CancellationToken ct) {
        TranscriptImportMark? mark;
        lock (_gate) mark = _marks.TryGetValue(server, out var sessions) && sessions.TryGetValue(Stream(sessionId, agentId), out var m) ? m : null;

        return FileMarkAsync(mark, path, ct);
    }

    static async Task<TranscriptImportMark?> FileMarkAsync(TranscriptImportMark? mark, string path, CancellationToken ct) {
        if (mark?.PrefixSha256 is not { } expected) return null;
        try {
            var actual = await TranscriptImportFingerprint.ReadPrefixAsync(path, mark.Lines, ct);
            return actual == expected ? mark : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    TranscriptImportMark? MatchingMark(string server, string stream, int watermark) {
        lock (_gate) {
            return _marks.TryGetValue(server, out var sessions)
                && sessions.TryGetValue(stream, out var mark)
                && mark.Watermark == watermark
                && mark.Lines > watermark
                    ? mark
                    : null;
        }
    }

    public void Record(string server, string sessionId, TranscriptImportMark mark, string? agentId = null) {
        lock (_gate) _pending[(server, Stream(sessionId, agentId))] = mark;
    }

    /// <summary>Marks <paramref name="completeLines"/> as delivered at the server's current watermark. A watermark the
    /// server cannot answer yet is asked for again by <see cref="ConfirmAsync"/>.</summary>
    public async Task RecordAsync(
            HttpClient httpClient, string baseUrl, string sessionId, int completeLines, CancellationToken ct, string? prefixSha256 = null, string? agentId = null,
            bool finished = false) {
        var delivered = new Delivered(baseUrl, sessionId, completeLines, prefixSha256, agentId, finished);
        if (!await SettleAsync(httpClient, delivered, ct)) lock (_gate) _unconfirmed.Add(delivered);
    }

    /// <summary>
    /// Asks again for every watermark <see cref="RecordAsync"/> could not read. The server authorizes <c>last-line</c>
    /// against its session projection, which trails the event store: right after a burst of imports it answers 404 for
    /// sessions it has already stored, and without a mark those sessions resend their ignored tail on the next import.
    /// The first round runs at once; later ones wait and run only once a round has settled something, since a server that
    /// refuses every probe shows no sign of catching up and a 404 alone cannot say it ever will. The budget cancels a
    /// probe still in flight, so a stalled request ends the wait rather than the client's own timeout.
    /// </summary>
    public async Task ConfirmAsync(HttpClient httpClient, TimeProvider time, CancellationToken ct) {
        List<Delivered> waiting;
        lock (_gate) {
            waiting = [.. _unconfirmed];
            _unconfirmed.Clear();
        }

        using var budget = new CancellationTokenSource(ConfirmBudget, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var caughtUp   = false;
        var idleRounds = 0;

        try {
            for (var round = 0; waiting.Count > 0; round++) {
                if (round > 0) await Task.Delay(ConfirmInterval, time, linked.Token);

                var unsettled = new List<Delivered>();
                await Parallel.ForEachAsync(waiting, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = linked.Token }, async (d, token) => {
                    if (!await SettleAsync(httpClient, d, token)) lock (unsettled) unsettled.Add(d);
                });

                if (unsettled.Count < waiting.Count) (caughtUp, idleRounds) = (true, 0);
                else idleRounds++;
                waiting = unsettled;

                if (!caughtUp || idleRounds >= MaxIdleRounds) break;
            }
        } catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested) { }
    }

    /// <summary>False when the server's answer may still change to one a mark can be taken at.</summary>
    async Task<bool> SettleAsync(HttpClient httpClient, Delivered d, CancellationToken ct) {
        try {
            var agent = d.AgentId is null ? "" : $"?agentId={Uri.EscapeDataString(d.AgentId)}";
            using var resp = await httpClient.GetAsync($"{d.Server}/api/sessions/{d.SessionId}/last-line{agent}", ct);
            if (resp.StatusCode == HttpStatusCode.NotFound || HttpClientExtensions.IsRetryableStatus(resp.StatusCode)) return false;

            if (resp.StatusCode == HttpStatusCode.NoContent) {
                if (d.Lines > 0) Record(d.Server, d.SessionId, new TranscriptImportMark(d.Lines, NoLines, d.PrefixSha256, d.Finished), d.AgentId);
                return true;
            }

            if (resp.StatusCode != HttpStatusCode.OK) return true;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.Num("last_line_number") is { } watermark && d.Lines > watermark)
                Record(d.Server, d.SessionId, new TranscriptImportMark(d.Lines, (int)watermark, d.PrefixSha256, d.Finished), d.AgentId);

            return true;
        } catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested) {
            return false;
        } catch (Exception e) when (e is JsonException or InvalidOperationException) {
            return true;
        }
    }

    readonly record struct Delivered(string Server, string SessionId, int Lines, string? PrefixSha256, string? AgentId, bool Finished);

    /// <summary>Merges this run's marks into the file. Best effort: a mark that never lands costs only a
    /// resend on the next import.</summary>
    public void Save() {
        lock (_gate) {
            if (_pending.Count == 0) return;

            try {
                using (_config.AcquireLock(FileName)) {
                    // A file that exists but cannot be read is left alone rather than replaced by this run's marks.
                    var onDisk = Read(_config, out var unreadable) ?? (unreadable ? null : Empty());
                    if (onDisk is null) return;

                    foreach (var ((server, stream), mark) in _pending) {
                        if (!onDisk.TryGetValue(server, out var sessions)) onDisk[server] = sessions = new(StringComparer.Ordinal);
                        sessions[stream] = mark;
                    }

                    Directory.CreateDirectory(_config.Directory);
                    AtomicFile.Replace(
                        _config.Path(FileName),
                        JsonSerializer.Serialize(onDisk, TranscriptImportLedgerJsonContext.Default.DictionaryStringDictionaryStringTranscriptImportMark));
                }

                _pending.Clear();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException or AbandonedMutexException) { }
        }
    }

    static Dictionary<string, Dictionary<string, TranscriptImportMark>> Empty() => new(StringComparer.Ordinal);

    static Dictionary<string, Dictionary<string, TranscriptImportMark>>? Read(ConfigRoot config, out bool unreadable) {
        unreadable = false;

        try {
            var json  = File.ReadAllText(config.Path(FileName));
            var marks = JsonSerializer.Deserialize(json, TranscriptImportLedgerJsonContext.Default.DictionaryStringDictionaryStringTranscriptImportMark);

            return marks?
                .Where(s => s.Value is not null)
                .ToDictionary(
                    s => s.Key,
                    s => s.Value.Where(m => m.Value is not null).ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal),
                    StringComparer.Ordinal);
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException) {
            return null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            unreadable = true;

            return null;
        }
    }
}
