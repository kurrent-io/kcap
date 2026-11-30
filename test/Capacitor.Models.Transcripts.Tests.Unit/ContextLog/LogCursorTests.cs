using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Models.Transcripts.Tests.Unit.ContextLog;

public class LogCursorTests {
    [Test]
    [Arguments("0", true, 0UL)]
    [Arguments("18446744073709551615", true, ulong.MaxValue)]
    [Arguments("18446744073709551616", false, 0UL)]
    [Arguments("-1", false, 0UL)]
    [Arguments(" 5", false, 0UL)]
    [Arguments(null, false, 0UL)]
    public async Task TryParse_accepts_only_unsigned_decimal_digits(string? text, bool ok, ulong expected) {
        var parsed = LogCursor.TryParse(text, out var position);
        await Assert.That(parsed).IsEqualTo(ok);
        await Assert.That(position).IsEqualTo(expected);
    }

    [Test]
    public async Task Format_writes_invariant_decimal() {
        await Assert.That(LogCursor.Format(ulong.MaxValue)).IsEqualTo("18446744073709551615");
    }
}
