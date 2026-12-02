namespace Capacitor.Cli.Tests.Unit;

public class WindowsConsoleOutputTests {
    const uint Oem = 437;
    const uint Utf8 = 65001;
    const uint NoConsole = 0;

    [Test]
    public async Task A_command_writing_both_streams_to_the_console_gets_unicode() {
        await Assert.That(WindowsConsoleOutput.For(["local"], outputRedirected: false, errorRedirected: false, Oem, consoleWindow: true)).IsEqualTo((true, false, false, false));
        await Assert.That(WindowsConsoleOutput.For([], outputRedirected: false, errorRedirected: false, Oem, consoleWindow: true)).IsEqualTo((true, false, false, false));
    }

    /// <summary>An agent's shell tool, a pipe or a file reads UTF-8: under the console's code page an emoji left the
    /// CLI as "??" and a byte order mark as "?". A stream still on the console keeps the code page, since the two
    /// console streams share one encoding.</summary>
    [Test]
    public async Task A_redirected_stream_gets_utf8() {
        await Assert.That(WindowsConsoleOutput.For(["recap"], outputRedirected: true, errorRedirected: false, Utf8, consoleWindow: true)).IsEqualTo((false, true, false, false));
        await Assert.That(WindowsConsoleOutput.For(["recap"], outputRedirected: false, errorRedirected: true, Utf8, consoleWindow: true)).IsEqualTo((false, false, true, false));
        await Assert.That(WindowsConsoleOutput.For(["recap"], outputRedirected: true, errorRedirected: true, Utf8, consoleWindow: true)).IsEqualTo((false, true, true, false));
    }

    /// <summary>Windows PowerShell decodes a piped native command's output with the console's OEM code page, so
    /// UTF-8 decoration read there as mojibake; with no console there is no such reader.</summary>
    [Test]
    public async Task A_redirected_stream_under_an_oem_console_gets_ascii_decoration() {
        await Assert.That(WindowsConsoleOutput.For(["sessions"], outputRedirected: true, errorRedirected: false, Oem, consoleWindow: true)).IsEqualTo((false, true, false, true));
        await Assert.That(WindowsConsoleOutput.For(["sessions"], outputRedirected: true, errorRedirected: true, 850, consoleWindow: true)).IsEqualTo((false, true, true, true));
        await Assert.That(WindowsConsoleOutput.For(["sessions"], outputRedirected: true, errorRedirected: true, NoConsole, consoleWindow: true)).IsEqualTo((false, true, true, false));
    }

    /// <summary>A program parsing the output reads UTF-8, and "->" for a "→" in a title would be different data.</summary>
    [Test]
    public async Task Output_a_program_parses_keeps_its_characters_under_an_oem_console() {
        await Assert.That(WindowsConsoleOutput.For(["sessions", "--json"], outputRedirected: true, errorRedirected: true, Oem, consoleWindow: true)).IsEqualTo((false, true, true, false));
        await Assert.That(WindowsConsoleOutput.For(["hook", "--claude"], outputRedirected: true, errorRedirected: true, Oem, consoleWindow: true)).IsEqualTo((false, true, true, false));
    }

    /// <summary>The desktop app runs <c>kcap import</c> with <c>CreateNoWindow</c>, which hands it a hidden console on
    /// the OEM code page; the app matches the closing "imported · skipped · failed" line as written.</summary>
    [Test]
    public async Task A_redirected_stream_under_a_console_with_no_window_keeps_its_decoration() {
        await Assert.That(WindowsConsoleOutput.For(["import"], outputRedirected: true, errorRedirected: true, Oem, consoleWindow: false)).IsEqualTo((false, true, true, false));
    }

    [Test]
    public async Task Commands_writing_utf8_bytes_to_the_raw_stream_are_left_alone() {
        await Assert.That(WindowsConsoleOutput.For(["mcp"], outputRedirected: false, errorRedirected: false, Oem, consoleWindow: true)).IsEqualTo((false, false, false, false));
        await Assert.That(WindowsConsoleOutput.For(["mcp"], outputRedirected: true, errorRedirected: true, Oem, consoleWindow: true)).IsEqualTo((false, false, false, false));
        await Assert.That(WindowsConsoleOutput.For(["statusline"], outputRedirected: true, errorRedirected: true, Oem, consoleWindow: true)).IsEqualTo((false, false, false, false));
    }

    [Test]
    public async Task The_redirected_writer_writes_utf8_without_a_preamble() {
        using var stream = new MemoryStream();

        var writer = WindowsConsoleOutput.Utf8Writer(stream);
        writer.Write("é😀");

        await Assert.That(stream.ToArray()).IsEquivalentTo(new byte[] { 0xC3, 0xA9, 0xF0, 0x9F, 0x98, 0x80 });
    }

    [Test]
    public async Task The_ascii_decoration_writer_writes_marks_as_ascii_and_the_rest_as_utf8() {
        using var stream = new MemoryStream();

        var writer = WindowsConsoleOutput.Utf8Writer(stream, asciiDecoration: true);
        writer.Write("✓ é");

        await Assert.That(stream.ToArray()).IsEquivalentTo(new byte[] { (byte)'o', (byte)'k', (byte)' ', 0xC3, 0xA9 });
    }
}
