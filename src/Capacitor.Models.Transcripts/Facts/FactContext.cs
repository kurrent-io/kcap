namespace Capacitor.Models.Transcripts.Facts;

/// What a fact projection carries between the lines of one source. The caller owns one per source.
public abstract class FactContext {
    /// Everything needed to go on after the last projected line. A caller that stores it together with its cursor and the
    /// facts already returned neither loses nor repeats one across a restart. What waits for a later line is in it
    /// whole, so it can be as large as the fact that line completes.
    public abstract string Save();
}
