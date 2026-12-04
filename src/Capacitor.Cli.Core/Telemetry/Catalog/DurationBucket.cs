namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum DurationBucket { UnderOneSecond, OneToFiveSeconds, FiveToThirtySeconds, ThirtySecondsToTwoMinutes, TwoToTenMinutes, OverTenMinutes }

public static class DurationBuckets {
    public static DurationBucket From(TimeSpan duration) =>
        duration < TimeSpan.FromSeconds(1)  ? DurationBucket.UnderOneSecond
      : duration < TimeSpan.FromSeconds(5)  ? DurationBucket.OneToFiveSeconds
      : duration < TimeSpan.FromSeconds(30) ? DurationBucket.FiveToThirtySeconds
      : duration < TimeSpan.FromMinutes(2)  ? DurationBucket.ThirtySecondsToTwoMinutes
      : duration < TimeSpan.FromMinutes(10) ? DurationBucket.TwoToTenMinutes
      : DurationBucket.OverTenMinutes;

    public static string Wire(this DurationBucket bucket) => bucket switch {
        DurationBucket.UnderOneSecond            => "lt_1s",
        DurationBucket.OneToFiveSeconds          => "1_5s",
        DurationBucket.FiveToThirtySeconds       => "5_30s",
        DurationBucket.ThirtySecondsToTwoMinutes => "30s_2m",
        DurationBucket.TwoToTenMinutes           => "2_10m",
        _                                        => "gt_10m",
    };
}
