using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>A digest of everything a source continues from: where it stands in its transcript, which opening it is and
/// its whole state, so a damaged cursor is noticed as surely as damaged state. State entries combine in any order, because
/// a dictionary has none.</summary>
static class StateDigest {
    public static string Of(int generation, SourceCursor cursor, int position, int stateVersion, IReadOnlyDictionary<string, string> state) {
        var digest = UInt128.Zero;

        foreach (var (key, value) in state) digest ^= XxHash128.HashToUInt128(Encoding.UTF8.GetBytes($"{key.Length}:{key}{value}"));

        var where = string.Create(CultureInfo.InvariantCulture,
            $"{generation}|{cursor.NextLine}|{cursor.Offset}|{cursor.HeadLength}|{cursor.HeadHash}|{cursor.TailLength}|{cursor.TailHash}|{cursor.Unterminated}|{position}|{stateVersion}");

        digest ^= XxHash128.HashToUInt128(Encoding.UTF8.GetBytes(where));

        return string.Create(CultureInfo.InvariantCulture, $"{state.Count}:{digest:x32}");
    }
}
