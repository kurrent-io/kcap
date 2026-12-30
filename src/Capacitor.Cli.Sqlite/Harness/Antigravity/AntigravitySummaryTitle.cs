using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Titles;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Sqlite.Harness.Antigravity;

/// <summary>The product root's single <c>conversation_summaries.db</c> (beside <c>brain/</c> and
/// <c>conversations/</c>, keyed by the dashed <c>conversation_id</c>) carries one auto-generated <c>title</c> per
/// conversation. Antigravity records no rename signal, so a title here always reads as
/// <see cref="HarnessTitleKind.Auto"/>. The per-conversation <c>conversations/&lt;id&gt;.db</c> has no summary table.</summary>
public sealed class AntigravitySummaryTitle(string dbPath, string dashedConversationId) : IHarnessTitleStore {
    public static AntigravitySummaryTitle? ForTranscript(string transcriptPath) =>
        AntigravityPaths.SummaryDbFromTranscript(transcriptPath) is var (dbPath, conversationId)
            ? new AntigravitySummaryTitle(dbPath, conversationId)
            : null;

    public bool RecordsChangeTime => false;

    public StoreTitle? Read() => SqliteReadOnly.Read(dbPath, cmd => {
        cmd.CommandText = "SELECT title FROM conversation_summaries WHERE conversation_id = $id";
        cmd.Parameters.AddWithValue("$id", dashedConversationId);

        var title = cmd.ExecuteScalar() as string;

        return string.IsNullOrWhiteSpace(title) ? null : new StoreTitle(title.Trim(), HarnessTitleKind.Auto, null);
    });
}
