using System.Globalization;
using System.IO.Hashing;
using System.Text;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>A digest of a source's whole state. Entries combine in any order, because a dictionary has none.</summary>
static class StateDigest {
    public static string Of(IReadOnlyDictionary<string, string> state) {
        var digest = UInt128.Zero;

        foreach (var (key, value) in state) digest ^= XxHash128.HashToUInt128(Encoding.UTF8.GetBytes($"{key.Length}:{key}{value}"));

        return string.Create(CultureInfo.InvariantCulture, $"{state.Count}:{digest:x32}");
    }
}
