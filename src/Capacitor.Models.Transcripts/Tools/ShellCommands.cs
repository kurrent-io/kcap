using System.Globalization;
using System.Text.RegularExpressions;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// The shell commands whose whole request is known from their words. Each reader returns null for an option or operand it
/// does not know, never the part it did understand.
static partial class ShellCommands {
    static readonly string[] Directories = ["/bin/", "/usr/bin/", "/usr/local/bin/", "/opt/homebrew/bin/"];

    static readonly ShellOptions Cat = ShellOptions.Of("AbeEnstTuv", "",
        "number number-nonblank show-all show-ends show-nonprinting show-tabs squeeze-blank");

    static readonly ShellOptions HeadOrTail = ShellOptions.Of("qv", "nc", "quiet silent verbose", "lines bytes");

    static readonly ShellOptions Ls = ShellOptions.Of("1aAbBcCdFgGhHiklLmnopqrRsStuUxX", "",
        "all almost-all author classify color directory file-type full-time group-directories-first human-readable inode "
      + "numeric-uid-gid recursive reverse si size", "sort time time-style");

    static readonly ShellOptions Grep = ShellOptions.Of("0123456789abcEFGhHiIlLnoPqrRsUvwx", "ABCem",
        "basic-regexp color colour count extended-regexp files-with-matches files-without-match fixed-strings ignore-case invert-match "
      + "line-number line-regexp no-filename no-ignore-case no-messages only-matching perl-regexp quiet recursive dereference-recursive "
      + "silent text with-filename word-regexp",
        "after-context before-context context exclude exclude-dir include max-count regexp");

    static readonly ShellOptions Rg = ShellOptions.Of("0abcFHiIlLnNopPqsSuUvwx.", "ABCdeEgjmMtT",
        "case-sensitive column count count-matches files files-with-matches files-without-match fixed-strings follow heading hidden "
      + "ignore-case invert-match json line-number line-regexp multiline multiline-dotall no-config no-filename no-heading no-ignore "
      + "no-ignore-vcs no-line-number no-messages null only-matching pcre2 pretty quiet smart-case stats text trim unrestricted vimgrep "
      + "with-filename word-regexp",
        "after-context before-context color colors context encoding glob iglob max-columns max-count max-depth max-filesize maxdepth regexp sort "
      + "sortr threads type type-not");

    static readonly ShellOptions Curl = ShellOptions.Of("46fgikLNsSv", "AHmX",
        "compressed fail fail-with-body include insecure ipv4 ipv6 location no-buffer no-progress-meter show-error silent verbose",
        "connect-timeout header max-time request retry user-agent");

    /// A command's own name; null when it is run from anywhere but the directories a system or Homebrew installs to.
    public static string? NameOf(string word) =>
        !word.Contains('/') ? word
        : Array.Find(Directories, d => word.StartsWith(d, StringComparison.Ordinal)) is { } directory && word[directory.Length..] is var name && !name.Contains('/') ? name
        : null;

    public static bool IsPosixShell(string name) => name is "bash" or "sh" or "zsh" or "dash";

    /// A command that opens a pipeline, reading what its operands name.
    public static IReadOnlyList<ToolOperation>? Source(string[] words) {
        if (Unwrap(words) is not { Length: > 0 } command) return null;
        var (name, rest) = (command[0], command[1..]);

        return name switch {
            "cat"            => Files(Cat.Parse(rest)) is { } files ? [.. files.Select(f => ToolOperations.Read(f))] : null,
            "head" or "tail" => Ends(name, rest),
            "sed"            => rest is ["-n", var script, var file] && IsFile(file) && file[0] != '-' && Lines(script) is { } lines
                ? [ToolOperations.Read(file, lines.First, lines.Count)]
                : null,
            "ls"             => Listing(Ls.Parse(rest)),
            "grep"           => Grepped(Grep.Parse(rest)),
            "rg"             => Ripgrepped(Rg.Parse(rest)),
            "curl"           => Fetched(Curl.Parse(rest)),
            _                => null,
        };
    }

    /// A command fed by the one before it. One that only cuts the text short asks for nothing more. A search is of the
    /// text of a file; over a listing or another search's output it would be of names or matches, which no operation
    /// describes.
    public static IReadOnlyList<ToolOperation>? Filter(string[] words, IReadOnlyList<ToolOperation> upstream) {
        if (Unwrap(words) is not { Length: > 0 } command) return null;
        var (name, rest) = (command[0], command[1..]);

        return name switch {
            "cat"            => Cat.Parse(rest) is { Operands: [] or ["-"] } ? [] : null,
            "head" or "tail" => Counted(name, rest) is { Operands: [] } ? [] : null,
            "sed"            => rest is ["-n", var script] && Lines(script) is not null ? [] : null,
            "grep" when Reads(upstream) => Grep.Parse(rest) is { } grep && !IsRecursive(grep) && Pattern(grep) is ({ } query, []) ? [ToolOperations.SearchFiles(query)] : null,
            "rg" when Reads(upstream)   => Rg.Parse(rest) is { } rg && !rg.Has("files") && Pattern(rg) is ({ } query, []) ? [ToolOperations.SearchFiles(query)] : null,
            "tee"            => Files(new([], rest)) is { } files && rest.All(f => f[0] != '-' && !f.StartsWith("/dev/", StringComparison.Ordinal))
                ? [.. files.Select(f => ToolOperations.Change(ToolTerms.Change.Write, f))]
                : null,
            _                => null,
        };
    }

    static bool Reads(IReadOnlyList<ToolOperation> upstream) => upstream.All(o => o.TargetCase == ToolOperation.TargetOneofCase.FileRead);

    /// The command itself, out of kcap users' `rtk` proxy, whose other subcommands take arguments of their own.
    static string[]? Unwrap(string[] words) => words switch {
        ["rtk", "proxy", "rtk", ..]         => null,
        ["rtk", "proxy", _, ..]             => Unwrap(words[2..]),
        ["rtk", "cat" or "rg" or "sed", ..] => words[1..],
        [var command, ..]                   => NameOf(command) is { } name ? [name, .. words[1..]] : null,
        _                                   => null,
    };

    static bool IsFile(string operand) => operand.Length > 0 && operand != "-";

    static IReadOnlyList<string>? Files(ShellArguments? arguments) =>
        arguments is { Operands.Length: > 0 } && arguments.Operands.All(IsFile) ? arguments.Operands : null;

    static ShellArguments? Counted(string name, string[] words) {
        // The count as an option of its own: `head -20 file`.
        if (words is [var count, ..] && ShortCount().IsMatch(count)) words = ["-n", count[1..], .. words[1..]];
        if (HeadOrTail.Parse(words) is not { } arguments) return null;

        var lines = arguments.ValuesOf("n", "lines");
        var bytes = arguments.ValuesOf("c", "bytes");
        if (lines.Count + bytes.Count > 1) return null;
        if (name == "tail" && arguments.Operands.Any(o => o.StartsWith('+'))) return null;

        return lines.All(v => (name == "head" ? HeadCount() : TailCount()).IsMatch(v)) && bytes.All(v => ByteCount().IsMatch(v)) ? arguments : null;
    }

    static IReadOnlyList<ToolOperation>? Ends(string name, string[] words) {
        if (Counted(name, words) is not { } arguments || Files(arguments) is not { } files) return null;

        // The last lines of a file have no line number to give.
        var count = arguments.ValuesOf("n", "lines") is [var only] ? only : null;
        var first = name == "tail" && count is ['+', ..] ? Number(count[1..]) : null;
        var limit = name == "head" && count is not null ? Number(count) : null;

        return [.. files.Select(f => ToolOperations.Read(f, first, limit))];
    }

    /// `N,Mp`, `N,$p` or `Np`: printing a range is the one sed script that cannot write or run anything.
    static (long First, long? Count)? Lines(string script) {
        if (SedPrint().Match(script) is not { Success: true } match || Number(match.Groups["first"].Value) is not (> 0 and var first)) return null;
        if (!match.Groups["to"].Success) return (first, 1);
        if (match.Groups["to"].Value == "$") return (first, null);

        return Number(match.Groups["to"].Value) is { } last && last >= first ? (first, last - first + 1) : null;
    }

    static IReadOnlyList<ToolOperation>? Listing(ShellArguments? arguments) =>
        arguments is null || !arguments.Operands.All(IsFile) ? null : Scoped(arguments.Operands, path => ToolOperations.ListFiles(path));

    static IReadOnlyList<ToolOperation>? Grepped(ShellArguments? arguments) {
        if (arguments is null || Pattern(arguments) is not ({ } query, var paths)) return null;
        if (paths.Count == 0 && !IsRecursive(arguments) || !paths.All(IsFile)) return null;

        return Scoped(paths, path => ToolOperations.SearchFiles(query, path, Only(arguments.ValuesOf("include"))));
    }

    static IReadOnlyList<ToolOperation>? Ripgrepped(ShellArguments? arguments) {
        if (arguments is null) return null;

        var glob = Only(arguments.ValuesOf("g", "glob", "iglob"));
        if (arguments.Has("files"))
            return arguments.Has("e", "regexp") || !arguments.Operands.All(IsFile) ? null : Scoped(arguments.Operands, path => ToolOperations.ListFiles(path, glob));

        return Pattern(arguments) is ({ } query, var paths) && paths.All(IsFile) ? Scoped(paths, path => ToolOperations.SearchFiles(query, path, glob)) : null;
    }

    static IReadOnlyList<ToolOperation>? Fetched(ShellArguments? arguments) =>
        arguments is { Operands: [var url] }
     && arguments.ValuesOf("X", "request").All(m => m == "GET")
     && !arguments.ValuesOf("H", "header").Any(h => h.StartsWith('@'))
     && IsOneAddress(url)
            ? [ToolOperations.Fetch(url)]
            : null;

    /// curl fetches several addresses from one with brackets or braces. One with a user in it names a credential.
    static bool IsOneAddress(string url) =>
        (url.StartsWith("https://", StringComparison.Ordinal) || url.StartsWith("http://", StringComparison.Ordinal))
     && url.AsSpan().IndexOfAny("[]{}") < 0
     && Uri.TryCreate(url, UriKind.Absolute, out var address) && address.UserInfo.Length == 0;

    static bool IsRecursive(ShellArguments arguments) => arguments.Has("r", "R", "recursive", "dereference-recursive");

    /// The one pattern a search is for and the paths after it; several patterns have no single query.
    static (string? Query, IReadOnlyList<string> Paths) Pattern(ShellArguments arguments) => arguments.ValuesOf("e", "regexp") switch {
        [{ Length: > 0 } pattern]                                          => (pattern, arguments.Operands),
        [] when arguments.Operands is [{ Length: > 0 } pattern, .. var paths] => (pattern, paths),
        _                                                                  => (null, []),
    };

    /// The one name pattern a search is narrowed to. One that excludes names, and several together, have no place in it.
    static string? Only(IReadOnlyList<string> globs) => globs is [var glob] && !glob.StartsWith('!') ? glob : null;

    static IReadOnlyList<ToolOperation> Scoped(IReadOnlyList<string> paths, Func<string?, ToolOperation> operation) =>
        paths.Count == 0 ? [operation(null)] : [.. paths.Select(operation)];

    static long? Number(string digits) => long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    [GeneratedRegex(@"\A-[1-9][0-9]{0,8}\z")]
    private static partial Regex ShortCount();

    [GeneratedRegex(@"\A[1-9][0-9]{0,8}\z")]
    private static partial Regex HeadCount();

    [GeneratedRegex(@"\A[+-]?[1-9][0-9]{0,8}\z")]
    private static partial Regex TailCount();

    [GeneratedRegex(@"\A\+?[0-9]{1,12}[bkKmM]?\z")]
    private static partial Regex ByteCount();

    [GeneratedRegex(@"\A(?<first>[0-9]{1,9})(,(?<to>[0-9]{1,9}|\$))?p\z")]
    private static partial Regex SedPrint();
}
