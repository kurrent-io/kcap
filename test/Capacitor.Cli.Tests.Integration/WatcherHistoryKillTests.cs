using System.Text.Json;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.History;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>The real <c>kcap watch</c> with no server to reach, killed wherever it stands while its agent keeps writing.
/// What it recorded is what a watcher nobody killed records.</summary>
[ParallelLimiter<SubprocessLimit>]
public class WatcherHistoryKillTests {
    const string Session = "a1b2c3d4e5f60718293a4b5c6d7e8f90";

    [TempDir]         public required TempDir         Tmp     { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempHome]        public required TempHome        Home    { get; init; }

    [Test]
    public async Task A_watcher_killed_offline_again_and_again_records_what_an_undisturbed_one_does() {
        using var server     = new RefusingPort();
        using var killed     = new TempConfigRoot("killed");
        using var left       = new TempConfigRoot("left");
        var       rollout    = new CodexRollout();
        var       transcript = Tmp.CreateFile("t.jsonl");
        using var store      = await SignInAsync(killed, server.Url);

        // A turn at a time with its last record cut in half, so a kill can also fall between a record's two halves.
        using var writing = new CancellationTokenSource();
        var writer = Task.Run(async () => {
            while (!writing.IsCancellationRequested) {
                var turn = string.Concat(rollout.NextTurn().Select(line => line + "\n"));
                await File.AppendAllTextAsync(transcript, turn[..^40]);
                await Task.Delay(10);
                await File.AppendAllTextAsync(transcript, turn[^40..]);
            }
        });

        var recorded = 0;

        try {
            for (var kill = 0; kill < 6; kill++) {
                await using var watcher = await StartAsync(killed, server.Url, transcript);
                var before = recorded;
                await WaitAsync(async () => (recorded = await CountAsync(store, from: before) + before) > before, $"progress before kill {kill}", watcher);
                await Task.Delay(Random.Shared.Next(0, 60));
                await watcher.KillAsync();
            }
        } finally {
            await writing.CancelAsync();
            await writer;
        }

        var expected = await UndisturbedAsync(left, server.Url, transcript);
        await StopAfterAsync(killed, store, expected.Count, server.Url, transcript);

        await Assert.That(expected.Count).IsGreaterThan(rollout.Turns * 6);
        await Assert.That(await TextAsync(store)).IsEquivalentTo(expected, CollectionOrdering.Matching);

        // Each start took the source anew, and no line was consumed twice.
        var next = 0;

        await foreach (var range in store.ReadRangesAsync(Session, CancellationToken.None)) {
            await Assert.That(range.FromLine).IsEqualTo(next);
            next = range.ToLine;
        }

        await Assert.That(next).IsEqualTo(File.ReadLines(transcript).Count());
    }

    /// <summary>A watcher that never reached a server has only its own stop to record the end of the transcript at,
    /// whether the server refuses it or leaves its connect hanging.</summary>
    [Test, Arguments(false), Arguments(true)]
    public async Task A_watcher_stopped_offline_records_the_last_line(bool hangs) {
        Skip.When(OperatingSystem.IsWindows(), "SIGTERM is how this stops the watcher");

        using var refusing   = new RefusingPort();
        using var silent     = new SilentHost();
        var       url        = hangs ? silent.HttpsUrl : refusing.Url;
        using var config     = new TempConfigRoot("stopped");
        using var store      = await SignInAsync(config, url);
        var       transcript = Tmp.CreateFile("t.jsonl", string.Concat(new CodexRollout().NextTurn().Select(line => line + "\n")));

        await using var watcher = await StartAsync(config, url, transcript);
        await WaitAsync(async () => await CountAsync(store, 0) > 0, "the first turn", watcher);

        await File.AppendAllTextAsync(transcript, """{"timestamp":"2026-09-30T09:00:00.000Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"last words"}]}}""");
        watcher.SignalTerm();

        // Not the exit: a connect left hanging keeps the process for as long as its request may take.
        await WaitAsync(async () => (await TextAsync(store))[^1].Contains("last words", StringComparison.Ordinal), "the last line", watcher);
    }

    async Task<List<string>> UndisturbedAsync(TempConfigRoot config, string url, string transcript) {
        using var store = await SignInAsync(config, url);
        var lines = File.ReadLines(transcript).Count();

        await using var watcher = await StartAsync(config, url, transcript);
        await WaitAsync(async () => await LastLineAsync(store) == lines, "the undisturbed watcher to record it all", watcher);

        return await TextAsync(store);
    }

    async Task StopAfterAsync(TempConfigRoot config, ISessionHistory store, int events, string url, string transcript) {
        await using var watcher = await StartAsync(config, url, transcript);
        await WaitAsync(async () => await CountAsync(store, 0) >= events, "the last watcher to catch up", watcher);
    }

    Task<WatchedProcess> StartAsync(TempConfigRoot config, string url, string transcript) =>
        WatchedProcess.StartAsync(Daemons, config, Home, Tmp.PathTo($"watchers-{Path.GetFileName(config.Directory)}"), url, Session, transcript, "codex", history: true);

    /// <summary>Signs the machine in without a server, and opens the store that identity records into.</summary>
    static async Task<SqliteSessionHistory> SignInAsync(TempConfigRoot config, string url) {
        var tokens = new StoredTokens {
            AccessToken = AccessTokens.ForSubject("user-1"), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), GitHubUsername = "someone", ServerUrl = ServerIdentity.Canonicalize(url),
        };
        await AuthFixtures.NewTokenStore(config.Root).SaveAsync("default", tokens);

        return new SqliteSessionHistory(new HistoryLocation(config.Root).Database(HistoryIdentity.Of("default", url, tokens)!), () => {
            SqliteNativeResolver.Register();

            return true;
        }, TimeProvider.System);
    }

    static async Task WaitAsync(Func<Task<bool>> done, string step, WatchedProcess watcher) {
        using var deadline = new CancellationTokenSource(BoundedWait.Deadline);

        while (!await done()) {
            try {
                await Task.Delay(20, deadline.Token);
            } catch (OperationCanceledException) {
                throw new TimeoutException($"Stalled waiting for {step}.\n--- watcher log ---\n{watcher.Log()}");
            }
        }
    }

    static async Task<int> CountAsync(ISessionHistory store, int from) => await store.ReadAsync(Session, from, CancellationToken.None).CountAsync();

    static async Task<int> LastLineAsync(ISessionHistory store) =>
        await store.ReadRangesAsync(Session, CancellationToken.None).Select(range => range.ToLine).LastOrDefaultAsync();

    static async Task<List<string>> TextAsync(ISessionHistory store) =>
        await store.ReadAsync(Session, 0, CancellationToken.None).Select(e => $"{e.Position} {e.Source} {JsonSerializer.Serialize(e.Event)}").ToListAsync();
}
