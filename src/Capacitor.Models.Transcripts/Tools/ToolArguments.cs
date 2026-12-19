using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Tools;

/// Reads a call's recorded arguments. A missing value and one of another type both read as null.
public static class ToolArguments {
    extension(Struct? arguments) {
        public Value? Value(string key) => arguments is not null && arguments.Fields.TryGetValue(key, out var value) ? value : null;

        /// A non-empty string.
        public string? Str(string key) => arguments.Value(key) is { KindCase: Google.Protobuf.WellKnownTypes.Value.KindOneofCase.StringValue, StringValue: { Length: > 0 } text } ? text : null;

        /// A whole number.
        public long? Num(string key) =>
            arguments.Value(key) is { KindCase: Google.Protobuf.WellKnownTypes.Value.KindOneofCase.NumberValue } value
         && value.NumberValue is >= -9007199254740991 and <= 9007199254740991 && double.IsInteger(value.NumberValue)
                ? (long)value.NumberValue
                : null;

        public bool? Bool(string key) =>
            arguments.Value(key) is { KindCase: Google.Protobuf.WellKnownTypes.Value.KindOneofCase.BoolValue } value ? value.BoolValue : null;

        public Struct? Obj(string key) =>
            arguments.Value(key) is { KindCase: Google.Protobuf.WellKnownTypes.Value.KindOneofCase.StructValue } value ? value.StructValue : null;

        public RepeatedField<Value>? Arr(string key) =>
            arguments.Value(key) is { KindCase: Google.Protobuf.WellKnownTypes.Value.KindOneofCase.ListValue } value ? value.ListValue.Values : null;

        /// A list whose every item is a string, as an argument vector is; null when any is not.
        public IReadOnlyList<string>? Strings(string key) => arguments.Arr(key) is { } items ? items.AsStrings() : null;
    }

    public static IReadOnlyList<string>? AsStrings(this RepeatedField<Value> items) =>
        items.All(i => i.KindCase == Google.Protobuf.WellKnownTypes.Value.KindOneofCase.StringValue) ? [.. items.Select(i => i.StringValue)] : null;
}
