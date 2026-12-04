using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Daemon.Services;

internal static class LaunchFailureDetails {
    /// <summary>The server's own cap; the daemon never sends more.</summary>
    public const int MaxLength = 6000;

    const int    HeadBudget = 1500;
    const string Elision    = "\n[… cut to fit …]\n";

    /// <summary>The details of the first <see cref="ILaunchFailureDetails"/> in the exception, its inner exceptions or an
    /// aggregate's, redacted and capped; null when none carries any or redaction fails, so nothing unredacted is sent.</summary>
    public static string? From(Exception? ex) {
        var details = Find(ex)?.Details;

        return string.IsNullOrWhiteSpace(details) || Redacted(details) is not { } clean ? null : Cap(clean);
    }

    static string? Redacted(string details) {
        try {
            var budget = new RedactionBudget(TimeProvider.System, TimeSpan.FromMilliseconds(250));
            return SecretRedactor.WatcherPatterns.Redact(details, keyIsSecret: false, budget) ?? details;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>Keeps the first lines, which say what failed, and the end, where a log tail's fatal line is; the
    /// middle goes. Neither cut splits a surrogate pair.</summary>
    static string Cap(string details) {
        if (details.Length <= MaxLength) return details;

        var headEnd = HeadBudget;
        var newline = details.LastIndexOf('\n', headEnd - 1);
        if (newline > 0) headEnd = newline + 1;
        if (char.IsHighSurrogate(details[headEnd - 1])) headEnd--;

        var tailStart = details.Length - (MaxLength - headEnd - Elision.Length);
        if (char.IsLowSurrogate(details[tailStart])) tailStart++;

        return string.Concat(details.AsSpan(0, headEnd), Elision, details.AsSpan(tailStart));
    }

    static ILaunchFailureDetails? Find(Exception? ex) {
        if (ex is null) return null;
        if (ex is ILaunchFailureDetails self) return self;

        if (ex is AggregateException aggregate) {
            foreach (var inner in aggregate.InnerExceptions) {
                if (Find(inner) is { } found) return found;
            }

            return null;
        }

        return Find(ex.InnerException);
    }
}
