namespace Capacitor.Cli.Commands;

/// <summary>
/// Where a Claude or Codex subagent's transcript resumes. A child resumes where its last import marked it delivered,
/// while the server holds what it held then. An unmarked child starts over: the server's watermark counts only lines that
/// produced an event, so it cannot tell a tail it took without one from a tail it never got.
/// <para>The child-only pass over loaded sessions goes further, so that it costs a probe only for subagents that changed:
/// a child whose mark covers its file is passed over without asking the server, and an unmarked child the server holds to
/// its last line sends only its hooks. A hole an earlier lenient import left below that line, which that import reported
/// as dropped lines, stays; resending every subagent of every loaded session to find one would cost a full upload.</para>
/// </summary>
internal sealed class SubagentWatermarks(HttpClient http, string baseUrl, TimeProvider time, TranscriptImportLedger ledger) {
    /// <summary>
    /// Where to resume <paramref name="agentPath"/>, or null when nothing is left to send. <see cref="ChildStart.From"/>
    /// equals <see cref="ChildStart.Complete"/> when the lines are all held but no mark says the delivery finished: its stop
    /// may be the post that failed, so the subagent's hooks still go.
    /// </summary>
    /// <exception cref="HttpRequestException">The server could not answer the probe.</exception>
    /// <param name="repair">The child-only pass, which trusts a mark without asking and takes a held last line for delivery.</param>
    public async Task<ChildStart?> StartLineAsync(string sessionId, string agentId, string agentPath, bool repair, CancellationToken ct) {
        var complete = CompleteLineCount(agentPath);
        if (complete == 0 || repair && ledger.CoversSubagent(baseUrl, sessionId, agentId, complete)) return null;

        var read      = await new RoutedImportClient(http, time, baseUrl).FetchServerWatermarkAsync(sessionId, ct, agentId);
        var watermark = read ?? TranscriptImportLedger.NoLines;

        if (ledger.ResumeFrom(baseUrl, sessionId, watermark, agentId) is { } marked)
            return new ChildStart(Math.Min(marked, complete), complete, watermark);

        // A stream the server does not know is also how it answers a read that failed, so the mark's watermark stands in.
        var heldThrough = read ?? ledger.RecordedWatermark(baseUrl, sessionId, agentId) ?? TranscriptImportLedger.NoLines;

        return new ChildStart(repair && watermark + 1 >= complete ? complete : 0, complete, heldThrough);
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
/// <param name="HeldThrough">The last line the server already held: a resumed canonical route restates no usage on or before it.</param>
internal readonly record struct ChildStart(int From, int Complete, int HeldThrough) {
    internal bool HasLines => From < Complete;
}
