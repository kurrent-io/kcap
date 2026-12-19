using System.Globalization;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Tools;

/// A JSON Pointer (RFC 6901) rooted in one call's arguments.
public static class ToolInputPointer {
    const int MaxDepth = 16;

    public static string Of(params ReadOnlySpan<object> steps) {
        var pointer = "";
        foreach (var step in steps)
            pointer += "/" + (step is int index ? index.ToString(CultureInfo.InvariantCulture) : ((string)step).Replace("~", "~0").Replace("/", "~1"));
        return pointer;
    }

    /// The value the pointer names; null when it is malformed or names nothing.
    public static Value? Resolve(Struct? arguments, string path) {
        if (arguments is null || !path.StartsWith('/')) return null;

        var steps = path[1..].Split('/');
        if (steps.Length > MaxDepth) return null;

        var value = Value.ForStruct(arguments);
        foreach (var step in steps) {
            if (Key(step) is not { } key) return null;

            var next = value.KindCase switch {
                Value.KindOneofCase.StructValue => value.StructValue.Fields.GetValueOrDefault(key),
                Value.KindOneofCase.ListValue   => Index(key) is { } i && i < value.ListValue.Values.Count ? value.ListValue.Values[i] : null,
                _                               => null,
            };
            if (next is null) return null;

            value = next;
        }

        return value;
    }

    /// The text an input names: a string, or for a command an argument vector whose items are all strings.
    public static IReadOnlyList<string>? Text(Struct? arguments, string path, string role) => Resolve(arguments, path) switch {
        { KindCase: Value.KindOneofCase.StringValue } text => [text.StringValue],
        { KindCase: Value.KindOneofCase.ListValue } list when role == ToolTerms.Input.Command => list.ListValue.Values.AsStrings(),
        _ => null,
    };

    static string? Key(string step) {
        for (var i = step.IndexOf('~'); i >= 0; i = step.IndexOf('~', i + 1))
            if (i + 1 >= step.Length || step[i + 1] is not ('0' or '1')) return null;

        return step.Replace("~1", "/").Replace("~0", "~");
    }

    static int? Index(string key) =>
        key == "0" || key.Length > 0 && key[0] != '0' && key.All(char.IsAsciiDigit)
            ? int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : null
            : null;
}
