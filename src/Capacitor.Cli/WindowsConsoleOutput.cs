using System.Runtime.InteropServices;
using System.Text;
using Capacitor.Cli.Commands;

namespace Capacitor.Cli;

/// <summary>Console output on Windows in UTF-16, which .NET writes with <c>WriteConsoleW</c>. Under the OEM
/// code page a console starts in, the encoder best-fits what the page lacks: "…" prints as ".", "—" as "-",
/// an emoji as "??", and "→" as a control character the console draws as an empty box. The console's own
/// code page is left alone, so the shell and the children sharing the console see no change.</summary>
static partial class WindowsConsoleOutput {
    const uint Utf8CodePage = 65001;

    public static void UseUnicode(string[] args) {
        if (!OperatingSystem.IsWindows()) return;

        var (console, utf8Out, utf8Error, asciiDecoration) =
            For(args, Console.IsOutputRedirected, Console.IsErrorRedirected, GetConsoleOutputCP(), GetConsoleWindow() != 0);

        if (console) Console.OutputEncoding = Encoding.Unicode;
        if (utf8Out) Console.SetOut(Utf8Writer(Console.OpenStandardOutput(), asciiDecoration));
        if (utf8Error) Console.SetError(Utf8Writer(Console.OpenStandardError(), asciiDecoration));
        if (asciiDecoration) StatusGlyphs.UseAsciiDecoration();
    }

    /// <summary>UTF-16 only with both streams on the console, since they share the encoding. A redirected stream
    /// goes to an agent's shell tool, a pipe or a file, which read UTF-8. The MCP servers and the status line
    /// write UTF-8 to the raw output stream themselves.
    /// <para>Windows PowerShell decodes a native command's piped or captured output with the console's code page,
    /// so while a console with a window is attached on any page but UTF-8, the characters kcap decorates with go out
    /// as ASCII, which every reader decodes alike. That holds wherever they occur, user content included: a "→" in a
    /// recapped transcript or a session title is written as "->"; every other character stays UTF-8. A code page of
    /// 0 is no console. A console with no window is one a parent made hidden (the desktop app's <c>CreateNoWindow</c>), so no
    /// shell is reading it and the parent parses the UTF-8 lines as written. Output a program parses, <c>--json</c>
    /// or a hook's reply to its agent, keeps every character: rewriting it would change the data, not its look.</para></summary>
    internal static (bool Console, bool Utf8Out, bool Utf8Error, bool AsciiDecoration) For(
            string[] args, bool outputRedirected, bool errorRedirected, uint consoleCodePage, bool consoleWindow) =>
        args is ["mcp" or "statusline", ..]
            ? default
            : (!outputRedirected && !errorRedirected, outputRedirected, errorRedirected,
               (outputRedirected || errorRedirected) && consoleWindow && consoleCodePage is not (0 or Utf8CodePage)
            && !MachineRead(args));

    static bool MachineRead(string[] args) => args is ["hook", ..] || args.Contains("--json");

    internal static TextWriter Utf8Writer(Stream stream, bool asciiDecoration = false) {
        TextWriter writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };

        return TextWriter.Synchronized(asciiDecoration ? new DecorationAsciiWriter(writer) : writer);
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleOutputCP();

    [LibraryImport("kernel32.dll")]
    private static partial nint GetConsoleWindow();
}
