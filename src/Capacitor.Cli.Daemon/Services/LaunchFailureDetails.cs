namespace Capacitor.Cli.Daemon.Services;

internal static class LaunchFailureDetails {
    /// <summary>The server's own cap; the daemon never sends more.</summary>
    public const int MaxLength = 6000;

    /// <summary>The details of the first <see cref="ILaunchFailureDetails"/> in the exception, its inner exceptions or an aggregate's, capped; null when none carries any.</summary>
    public static string? From(Exception? ex) {
        var details = Find(ex)?.Details;

        return string.IsNullOrWhiteSpace(details) ? null
            : details.Length <= MaxLength ? details
            : details[..MaxLength];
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
