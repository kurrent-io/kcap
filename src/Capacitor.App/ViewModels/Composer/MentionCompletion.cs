using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Files;

namespace Capacitor.App.ViewModels.Composer;

/// Each listing is read once per query and dropped when it ends, so the next one sees files created since.
public sealed partial class MentionCompletion(
        Func<string, Task<IReadOnlyList<string>>> repoFiles,
        Func<string, string, Task<IReadOnlyList<string>>> folderEntries) {
    readonly Dictionary<string, Task<IReadOnlyList<string>>> _folders = new(StringComparer.Ordinal);
    Task<IReadOnlyList<string>>? _repo;

    [GeneratedRegex("""(?:^|\s)(@(?:"(?<q>[^"]*)|(?<q>\S*)))$""")]
    private static partial Regex Query();

    /// Null when no "@query" ends at the caret.
    public async Task<IReadOnlyList<object>?> RowsAsync(string text, int caret, ComposerContext context) {
        if (Query().Match(text[..caret]) is not { Success: true } match) {
            Reset();
            return null;
        }

        var query = match.Groups["q"].Value;
        if (FileSearch.FolderOf(query) is { } folder) {
            if (!_folders.TryGetValue(folder, out var names)) _folders[folder] = names = folderEntries(context.Directory, folder);

            return [.. FileSearch.RankFolder(await names, folder, query[folder.Length..]).Select(path => new FileMention(path))];
        }

        return [.. FileSearch.RankRepo(await (_repo ??= repoFiles(context.Directory)), query).Select(path => new FileMention(path))];
    }

    public void Reset() {
        _repo = null;
        _folders.Clear();
    }

    /// A folder goes in without a trailing space or closing quote, so the query carries on into it.
    public static (string Text, int Caret) Insert(FileMention mention, string text, int caret) {
        var start = Query().Match(text[..caret]).Groups[1].Index;
        var path = mention.Path;
        var quote = path.Any(char.IsWhiteSpace) ? "\"" : "";
        var inserted = path.EndsWith('/') ? $"@{quote}{path}" : $"@{quote}{path}{quote} ";

        return (text[..start] + inserted + text[caret..], start + inserted.Length);
    }
}
