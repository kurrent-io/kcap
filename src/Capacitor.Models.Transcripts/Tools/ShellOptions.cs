using System.Collections.Frozen;

namespace Capacitor.Models.Transcripts.Tools;

/// The options of one command that leave its meaning alone. Any other option makes the command unreadable.
/// <param name="Flags">Short options without a value, one letter each.</param>
/// <param name="Values">Short options that take one.</param>
/// <param name="LongChoices">Long options that stand alone or take a value after an equals sign, and only there.</param>
sealed record ShellOptions(string Flags, string Values, FrozenSet<string> LongFlags, FrozenSet<string> LongValues, FrozenSet<string> LongChoices) {
    public static ShellOptions Of(string flags, string values, string longFlags = "", string longValues = "", string longChoices = "") =>
        new(flags, values, Names(longFlags), Names(longValues), Names(longChoices));

    static FrozenSet<string> Names(string names) => names.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToFrozenSet(StringComparer.Ordinal);

    /// Null when a word is an option that is not listed, or one without its value. Options are read wherever they stand,
    /// after an operand too.
    public ShellArguments? Parse(IEnumerable<string> words) {
        var options  = new List<(string Name, string? Value)>();
        var operands = new List<string>();
        var rest     = new Queue<string>(words);

        while (rest.TryDequeue(out var word)) {
            if (word == "--") {
                operands.AddRange(rest);
                break;
            }

            if (word.Length < 2 || word[0] != '-') operands.Add(word);
            else if (word[1] == '-') {
                if (!Long(word[2..], rest, options)) return null;
            } else if (!Short(word[1..], rest, options)) return null;
        }

        return new(options, [.. operands]);
    }

    bool Long(string word, Queue<string> rest, List<(string, string?)> options) {
        var equals = word.IndexOf('=');
        var name   = equals < 0 ? word : word[..equals];
        var value  = equals < 0 ? null : word[(equals + 1)..];

        if (LongValues.Contains(name)) {
            if (value is null && !rest.TryDequeue(out value)) return false;
        } else if (!LongChoices.Contains(name) && !(value is null && LongFlags.Contains(name))) return false;

        options.Add((name, value));
        return true;
    }

    bool Short(string letters, Queue<string> rest, List<(string, string?)> options) {
        for (var i = 0; i < letters.Length; i++) {
            var name = letters[i].ToString();
            if (Flags.Contains(letters[i])) {
                options.Add((name, null));
                continue;
            }

            if (!Values.Contains(letters[i])) return false;

            string? value = letters[(i + 1)..];
            if (value.Length == 0 && !rest.TryDequeue(out value)) return false;

            options.Add((name, value));
            return true;
        }

        return true;
    }
}
