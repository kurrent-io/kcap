namespace Capacitor.Cli.Ide;

/// <param name="Selected">The index into <paramref name="Options"/> the terminal has highlighted.</param>
/// <param name="Screen">The terminal's text as it shows the dialog.</param>
internal sealed record AgentTerminalDialog(string Heading, string Body, string[] Options, int Selected, string Screen);
