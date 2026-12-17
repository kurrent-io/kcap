using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;

namespace Capacitor.Cli.Ide;

/// <summary>Writes a message the way the agent's coding tool reads it.</summary>
internal static class MessageSpelling {
    /// <summary>Starts a shell command where the tool runs one.</summary>
    const char Shell = '!';

    /// <summary>Whether the agent's own list decides how a command is written: only a tool that runs listed commands by
    /// another symbol than <c>/</c> needs it.</summary>
    public static bool NeedsCommands(IReadOnlyList<MessagePiece> message, string vendor) =>
        CommandSpelling.SigilOf(HarnessId.From(vendor)) != CommandSpelling.Slash && message.Any(piece => piece.Command is not null);

    /// <param name="commands">The agent's commands; empty where they are not known.</param>
    public static string Write(IReadOnlyList<MessagePiece> message, string vendor, IReadOnlyList<HostedAgentCommand> commands) {
        var written = new StringBuilder();
        foreach (var piece in message) {
            if (piece.Command is { } command) {
                var listed = commands.Any(known => string.Equals(known.Name, command, StringComparison.Ordinal));
                written.Append(listed ? CommandSpelling.SigilOf(HarnessId.From(vendor)) : CommandSpelling.Slash).Append(command);
            } else if (piece.File is { } file) {
                written.Append(file.Any(char.IsWhiteSpace) ? $"@\"{file}\"" : $"@{file}");
            } else {
                written.Append(piece.Text);
            }
        }

        // A tool runs a message that opens with the symbol as a shell command; a space before it keeps it text.
        if (written is [Shell, ..]) written.Insert(0, ' ');

        return written.ToString();
    }

    public static string WriteShell(string command) => $"{Shell}{command.TrimStart()}";

    public static MessagePiece[] Read(MessagePiece[] message) {
        foreach (var piece in message) {
            if (piece is null || (piece.Text is null ? 0 : 1) + (piece.Command is null ? 0 : 1) + (piece.File is null ? 0 : 1) != 1)
                throw IdeHost.InvalidParams("each piece of a message is one of text, command or file");
            if (piece.Command is { } command && (command.Length == 0 || command.Any(char.IsWhiteSpace)))
                throw IdeHost.InvalidParams("a command is its name alone");
            if (piece.File is { } file && (string.IsNullOrWhiteSpace(file) || file.Any(c => c is '"' or '\r' or '\n')))
                throw IdeHost.InvalidParams("a file is its path, without quotes or line breaks");
        }

        return message.All(piece => string.IsNullOrWhiteSpace(piece.Text) && piece is { Command: null, File: null })
            ? throw IdeHost.InvalidParams("message is empty")
            : message;
    }
}
