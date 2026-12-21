using System.Text;

namespace Capacitor.Cli.Tests.Unit;

public class DecorationAsciiWriterTests {
    const string Decorated = "a … b — c → d ✓ ─┼─ │ • é 😀";
    const string Ascii     = "a ... b - c -> d ok -+- | * é 😀";

    static (DecorationAsciiWriter Writer, MemoryStream Stream) Open() {
        var stream = new MemoryStream();
        var inner  = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };

        return (new DecorationAsciiWriter(inner), stream);
    }

    [Test]
    public async Task A_string_has_its_decoration_as_ascii_and_the_rest_as_utf8_without_a_preamble() {
        var (writer, stream) = Open();
        await using var _ = writer;

        writer.Write(Decorated);
        writer.Flush();

        await Assert.That(stream.ToArray()).IsEquivalentTo(Encoding.UTF8.GetBytes(Ascii));
    }

    [Test]
    public async Task A_span_and_a_line_map_the_same_way() {
        var (writer, stream) = Open();
        await using var _ = writer;

        writer.Write(Decorated.AsSpan());
        writer.WriteLine(Decorated);
        writer.Flush();

        await Assert.That(Encoding.UTF8.GetString(stream.ToArray())).IsEqualTo(Ascii + Ascii + writer.NewLine);
    }

    /// <summary>Spectre and the console streams write one character at a time too; a surrogate pair split across two
    /// writes must still reach the encoder as one emoji.</summary>
    [Test]
    public async Task Single_characters_map_and_a_split_surrogate_pair_stays_intact() {
        var (writer, stream) = Open();
        await using var _ = writer;

        foreach (var c in Decorated) writer.Write(c);
        writer.Flush();

        await Assert.That(Encoding.UTF8.GetString(stream.ToArray())).IsEqualTo(Ascii);
    }

    [Test]
    public async Task It_reports_the_inner_writers_encoding() {
        await using var writer = Open().Writer;

        await Assert.That(writer.Encoding.CodePage).IsEqualTo(65001);
    }
}
