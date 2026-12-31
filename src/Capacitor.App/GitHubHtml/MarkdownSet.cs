using Markdig;

namespace Capacitor.App.GitHubHtml;

public static class MarkdownSet {
    /// The markdown the app reads beyond CommonMark. Listed here because MarkView's own set also reads
    /// HTML, which the app shows as source in chat and reads by its own rules in GitHub text.
    public static MarkdownPipelineBuilder UseAppExtensions(this MarkdownPipelineBuilder builder) =>
        builder
            .UseAutoLinks()
            .UseCjkFriendlyEmphasis()
            .UseEmojiAndSmiley(enableSmileys: false)
            .UseEmphasisExtras()
            .UseGridTables()
            .UsePipeTables()
            .UseTaskLists()
            .UseYamlFrontMatter();
}
