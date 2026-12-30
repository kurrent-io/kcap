using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.History;
using Capacitor.Cli.Sqlite.History;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>One machine's local history under a throwaway configuration root. Every recorder it starts shares nothing with
/// the last but the disk, as a new process would.</summary>
sealed class HistoryMachine : IDisposable {
    public const string Session = "a1b2c3d4e5f60718293a4b5c6d7e8f90";

    readonly TempConfigRoot     _config = new("history");
    readonly TempDaemonStore    _daemons = new("hist");
    readonly List<LocalHistory> _opened = [];
    readonly List<string>       _log    = [];

    public TempConfigRoot Config => _config;

    public TempDaemonStore Daemons => _daemons;

    public HistoryWhereabouts Whereabouts => field ??= new(_daemons.Store);

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 9, 4, 10, 0, 0, TimeSpan.Zero));

    /// <summary>Frozen unless a test moves it, so a loaded machine cannot run a redaction out of its budget.</summary>
    public TimeProvider RedactionClock { get; set; } = new SwitchableRedactionClock { Exhausted = false };

    public HistoryIdentity? SignedIn { get; set; } = new("default", "https://kcap.example", "GitHubApp:1");

    public SourceReader Reader { get; set; } = new();

    /// <summary>Stands between a recorder and its store, for a test that makes a commit fail.</summary>
    public Func<ISessionHistory, ISessionHistory> Through { get; set; } = store => store;

    /// <summary>What the log does before it takes a message, for a test where it cannot.</summary>
    public Action Logging { get; set; } = () => { };

    public IReadOnlyList<string> Log {
        get {
            lock (_log) return [.. _log];
        }
    }

    public RecorderContext Context(LocalHistory? history = null) =>
        new(new CapacitorServer("http://127.0.0.1:1", _config.Root, Resolutions.None(_config.Root)), new FakeRecorderHousekeeping(), RedactionClock, Write, () => { }) {
            History = history,
        };

    public LocalHistory Local(TimeProvider? time = null) {
        var local = new LocalHistory(_config.Root, () => Task.FromResult(SignedIn), Whereabouts, path => Through(Open(path, time ?? Time)));
        _opened.Add(local);

        return local;
    }

    public HistoryRecorder Recorder(string path, string vendor = "codex", string? agentId = null, SharedRowStamper? stamper = null, Func<bool>? mayRecord = null, TimeProvider? time = null) {
        var local   = Local(time);
        var context = Context(local);

        return new(new(Session, agentId, path, vendor, null), local, stamper ?? new(new NoStamps()), time ?? Time, context.Server, context.RedactionClock, context.Log, mayRecord ?? (() => true)) { Reader = Reader };
    }

    /// <summary>Records the transcript to its end in a recorder of its own.</summary>
    public async Task<HistoryRecorder> RecordAsync(string path, string vendor = "codex", string? agentId = null) {
        var recorder = Recorder(path, vendor, agentId);
        while (await recorder.StepAsync(final: true, CancellationToken.None)) { }

        return recorder;
    }

    /// <summary>The store of whoever is signed in, as a reader opens it.</summary>
    public ISessionHistory Store() => Open(Database(), Time);

    public string Database() => new HistoryLocation(_config.Root).Database(SignedIn!);

    public async Task<List<RecordedEvent>> EventsAsync() => await Store().ReadAsync(Session, 0, CancellationToken.None).ToListAsync();

    /// <summary>The history as text, everything a reader is given included.</summary>
    public async Task<List<string>> TextAsync() => [.. (await EventsAsync()).Select(Text)];

    public static string Text(RecordedEvent e) => $"{e.Position} {e.Source} {JsonSerializer.Serialize(e.Event)}";

    /// <summary>The reasons reported outside any store, as a status would read them.</summary>
    public IReadOnlyList<HistoryBlock> Reported() {
        var directory = new HistoryLocation(_config.Root).BlockedDirectory;

        return Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*.json").Select(file => JsonSerializer.Deserialize(File.ReadAllText(file), HistoryJsonContext.Default.HistoryBlock)!)]
            : [];
    }

    /// <summary>The names of the files under the configuration root whose bytes have <paramref name="text"/> in them.</summary>
    public IReadOnlyList<string> FilesHolding(string text) =>
        [.. Directory.EnumerateFiles(_config.Directory, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllTextShared(file).Contains(text, StringComparison.Ordinal)).Select(file => Path.GetFileName(file))];

    public void Dispose() {
        foreach (var local in _opened) local.Dispose();
        _config.Dispose();
        _daemons.Dispose();
    }

    static SqliteSessionHistory Open(string path, TimeProvider time) => new(path, time);

    void Write(string message) {
        Logging();
        lock (_log) _log.Add(message);
    }
}
