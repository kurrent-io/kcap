namespace Capacitor.Cli.Commands;

/// <summary>
/// Where a Claude or Codex subagent's transcript resumes: past the last line the server holds for that agent's
/// stream, or past what <see cref="TranscriptImportLedger"/> marked as delivered at that watermark. A subagent whose
/// mark already covers its file is passed over without asking the server, so a pass over every subagent of every
/// loaded session costs a probe only for those that changed.
/// </summary>
internal sealed class SubagentWatermarks(HttpClient http, string baseUrl, TimeProvider time, TranscriptImportLedger ledger) {
    /// <summary>
    /// Where to resume <paramref name="agentPath"/>, or null when a mark says it was delivered in full, stop included.
    /// <see cref="ChildStart.From"/> equals <see cref="ChildStart.Complete"/> when the server holds every line but no
    /// mark says the delivery finished: its stop may be the post that failed, so the subagent's hooks still go.
    /// </summary>
    /// <exception cref="HttpRequestException">The server could not answer the probe.</exception>
    public async Task<ChildStart?> StartLineAsync(string sessionId, string agentId, string agentPath, CancellationToken ct) {
        var complete = CompleteLineCount(agentPath);
        if (complete == 0 || ledger.CoversSubagent(baseUrl, sessionId, agentId, complete)) return null;

        if (await new RoutedImportClient(http, time, baseUrl).FetchServerLastLineAsync(sessionId, ct, agentId) is not { } watermark)
            return new ChildStart(0, complete);

        var from = ledger.ResumeFrom(baseUrl, sessionId, watermark, agentId) ?? watermark + 1;

        return new ChildStart(Math.Min(from, complete), complete);
    }

    /// <summary>Marks <paramref name="completeLines"/> of the subagent's transcript as delivered.</summary>
    public Task DeliveredAsync(string sessionId, string agentId, int completeLines, CancellationToken ct) =>
        completeLines > 0 ? ledger.RecordAsync(http, baseUrl, sessionId, completeLines, ct, agentId: agentId) : Task.CompletedTask;

    /// <summary>Marks the subagent as finished with, so no later pass sends it again.</summary>
    public void Abandon(string sessionId, string agentId, string agentPath) =>
        ledger.Record(baseUrl, sessionId, new TranscriptImportMark(CompleteLineCount(agentPath), TranscriptImportLedger.NoLines), agentId);

    /// <summary>Lines a newline has ended; a last line still being written is not counted.</summary>
    static int CompleteLineCount(string path) {
        try {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buffer = stackalloc byte[64 * 1024];
            var lines = 0;
            int read;
            while ((read = stream.Read(buffer)) > 0) lines += buffer[..read].Count((byte)'\n');

            return lines;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return 0;
        }
    }
}

/// <param name="From">The first line to send.</param>
/// <param name="Complete">The complete lines the transcript holds; nothing is left to send when it equals <paramref name="From"/>.</param>
internal readonly record struct ChildStart(int From, int Complete) {
    internal bool HasLines => From < Complete;
}
