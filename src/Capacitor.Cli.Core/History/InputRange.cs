namespace Capacitor.Cli.Core.History;

/// <summary>Input history holds, and the position that holds the last of it. Whoever tracks a source by line may advance
/// past <paramref name="ToLine"/> only once <paramref name="Position"/> is where it needs to be.</summary>
/// <param name="ToLine">The first line after the range.</param>
/// <param name="Position">-1 when nothing before the range's end has produced an event.</param>
public sealed record InputRange(string Source, int FromLine, int ToLine, int Position);
