using System.Globalization;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Commands;

/// <summary>The options of <c>kcap mcp --toolsets</c>. Anything not recognised is refused: they narrow what an agent may do,
/// so one that is misspelled must not start a server without the limit. Only an unknown toolset is let through, with a
/// <see cref="Warning"/>: a config can be newer than this kcap, and leaving a toolset out only ever serves less.</summary>
/// <param name="Pr">The PR the review tools are about when a call names none.</param>
/// <param name="Driver">See <see cref="DriverVendor"/>.</param>
sealed record McpToolsetOptions(IReadOnlySet<string> Toolsets, bool ReadOnly, PrIdentity? Pr, string? Driver) {
    const string ToolsetsOption = "--toolsets", ReadOnlyOption = "--read-only", DriverOption = "--driver";

    static readonly string[] PrOptions = ["--owner", "--repo", "--pr"];
    static readonly string[] Valued    = [ToolsetsOption, DriverOption, "--server-url", .. PrOptions];
    static readonly string[] Flags     = [ReadOnlyOption, "--no-update-check"];

    static readonly string Known = $"Toolsets, separated by commas: {string.Join(", ", KcapMcpToolsets.Names)}.";

    static readonly string Usage =
        "Usage: kcap mcp --toolsets <names> [--read-only] [--owner <owner> --repo <repo> --pr <number>] [--driver <vendor>] " +
        $"[--server-url <url>] [--no-update-check]. {Known}";

    /// <summary>What to tell the user although the server starts, null when there is nothing.</summary>
    public string? Warning { get; init; }

    /// <summary>The first of these options given to one of the commands that serve a single toolset, null when there is
    /// none. Such a command refuses it: ignoring it would serve more than it was asked to.</summary>
    /// <param name="args">What comes after the command.</param>
    public static string? MisplacedIn(IEnumerable<string> args) =>
        args.FirstOrDefault(a => a.Split('=')[0] is ToolsetsOption or ReadOnlyOption);

    /// <param name="args">What comes after <c>kcap mcp</c>.</param>
    /// <param name="refusal">Why nothing was parsed, null when something was.</param>
    public static McpToolsetOptions? Parse(string[] args, out string? refusal) {
        var given = new Dictionary<string, string>();
        var why   = Read(args, given);

        HashSet<string> toolsets = [];
        List<string> unknown = [];
        why ??= ReadToolsets(given, toolsets, unknown);

        PrIdentity? pr = null;
        why ??= ReadPr(given, toolsets, out pr);

        if (why is null && given.ContainsKey(DriverOption) && !toolsets.Contains("flows")) why = $"{DriverOption} needs the flows toolset.";

        refusal = why is null ? null : $"kcap mcp: {why} {Usage}";
        if (why is not null) return null;

        return new(toolsets, given.ContainsKey(ReadOnlyOption), pr, given.GetValueOrDefault(DriverOption)) {
            Warning = unknown.Count == 0 ? null : $"kcap mcp: {NotToolsets(unknown)} and left out. {Known}",
        };
    }

    /// <returns>Why it is refused, null when it is not; so too the other readers.</returns>
    static string? Read(string[] args, Dictionary<string, string> given) {
        for (var i = 0; i < args.Length; i++) {
            var name  = args[i];
            var value = "";

            if (Valued.Contains(name)) {
                if (i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    return $"{name} needs a value.";
                value = args[++i];
            } else if (!Flags.Contains(name)) {
                return $"`{name}` is not recognised.";
            }

            if (!given.TryAdd(name, value)) return $"{name} is given twice.";
        }

        return null;
    }

    static string? ReadToolsets(Dictionary<string, string> given, HashSet<string> toolsets, List<string> unknown) {
        if (!given.TryGetValue(ToolsetsOption, out var list)) return $"{ToolsetsOption} is required.";

        foreach (var name in list.Split(',', StringSplitOptions.TrimEntries)) {
            if (name.Length == 0) return $"{ToolsetsOption} has an empty name.";
            if (toolsets.Contains(name) || unknown.Contains(name)) return $"{ToolsetsOption} names `{name}` twice.";
            if (KcapMcpToolsets.Names.Contains(name)) toolsets.Add(name);
            else unknown.Add(name);
        }

        return toolsets.Count == 0 ? $"{NotToolsets(unknown)}." : null;
    }

    static string NotToolsets(List<string> unknown) =>
        $"{string.Join(", ", unknown.Select(n => $"`{n}`"))} {(unknown.Count == 1 ? "is not a toolset" : "are not toolsets")} this kcap knows";

    static string? ReadPr(Dictionary<string, string> given, HashSet<string> toolsets, out PrIdentity? pr) {
        pr = null;
        if (!PrOptions.Any(given.ContainsKey)) return null;
        if (!toolsets.Contains("review")) return "--owner, --repo and --pr need the review toolset.";
        if (!PrOptions.All(given.ContainsKey)) return "--owner, --repo and --pr go together.";
        if (!int.TryParse(given["--pr"], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number == 0)
            return $"--pr takes a pull request number, not `{given["--pr"]}`.";

        pr = new(given["--owner"], given["--repo"], number);
        return null;
    }
}
