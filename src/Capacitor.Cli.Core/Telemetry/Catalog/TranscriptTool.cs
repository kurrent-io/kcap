namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>A tool of the desktop app's chat transcript.</summary>
public enum TranscriptTool { Find, Bookmark }

public static class TranscriptTools {
    public static string Wire(this TranscriptTool tool) => tool == TranscriptTool.Find ? "find" : "bookmark";
}
