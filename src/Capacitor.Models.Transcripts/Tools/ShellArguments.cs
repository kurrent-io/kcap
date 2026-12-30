namespace Capacitor.Models.Transcripts.Tools;

/// One command's options, each under the name it was written with, and its operands in order.
sealed record ShellArguments(IReadOnlyList<(string Name, string? Value)> Options, string[] Operands) {
    public bool Has(params ReadOnlySpan<string> names) {
        foreach (var (name, _) in Options)
            if (names.Contains(name)) return true;

        return false;
    }

    public IReadOnlyList<string> ValuesOf(params string[] names) => [.. Options.Where(o => names.Contains(o.Name)).Select(o => o.Value!)];
}
