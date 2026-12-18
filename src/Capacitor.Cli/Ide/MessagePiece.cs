namespace Capacitor.Cli.Ide;

/// <summary>One piece of a message, holding exactly one of these.</summary>
/// <param name="Text">What the person wrote, spaces around the other pieces included. One that opens a message with the
/// symbol of a shell command or a command goes out with a space before it, so it is not taken for one.</param>
/// <param name="Command">A skill's or a command's name, without the symbol it was typed with. A name the agent does not
/// list goes out as <c>/name</c>.</param>
/// <param name="File">A file's path, relative to the agent's folder or absolute.</param>
internal sealed record MessagePiece(string? Text = null, string? Command = null, string? File = null);
