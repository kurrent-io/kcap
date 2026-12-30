using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// The `antigravity` extension slug, shaped as the server's records serialize. The server's read side counts a
/// tool result carrying this slug as a failure.
public static class AntigravityExtension {
    public const string Slug       = "antigravity";
    public const string IsError    = "is_error";
    public const string NativeName = "native_name";

    public static Struct ToolResultFailed() {
        return new Struct { Fields = { [IsError] = Value.ForBool(true) } };
    }

    /// The tool's own name, on a call the projection translated and on an interrupt it made from an interaction tool.
    public static Struct Native(string nativeName) {
        return new Struct { Fields = { [NativeName] = Value.ForString(nativeName) } };
    }
}
