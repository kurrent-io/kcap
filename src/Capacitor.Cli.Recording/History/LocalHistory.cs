using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Skills;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Recording.History;

/// <summary>This machine's history as one process records into it: a store for each identity, and the small files kept
/// outside any store.</summary>
/// <param name="identity">Who is signed in now, or null. Asked again as recording goes on, because that can change
/// under a running session.</param>
/// <param name="whereabouts">Where every session recorded here is noted first.</param>
/// <param name="open">Opens the store at a path, with the process's own SQLite engine.</param>
public sealed class LocalHistory(
        ConfigRoot config, Func<Task<HistoryIdentity?>> identity, HistoryWhereabouts whereabouts, Func<string, ISessionHistory> open) : IDisposable {
    /// <summary>Turns local history on for this process. It runs beside the recording that sends to the server.</summary>
    public const string EnvVar = "KCAP_LOCAL_HISTORY";

    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    readonly HistoryLocation _location = new(config);

    readonly ConcurrentDictionary<string, Lazy<ISessionHistory>> _stores = new(StringComparer.Ordinal);

    /// <summary>Deletes what any store on this machine holds of a session, for a person who takes it back. Needs no sign-in
    /// and works with <see cref="IsOn"/> off, because what is there can be older than either. One cut short is left for
    /// <see cref="FinishDeletionsAsync"/>.</summary>
    /// <returns>Why some of it may still be there, or null.</returns>
    public static async Task<string?> DeleteAsync(ConfigRoot config, string sessionId, Func<string, ISessionHistory> open, CancellationToken ct) {
        var     location = new HistoryLocation(config);
        var     session  = SessionIds.Canonical(sessionId) ?? sessionId;
        string? failed   = null;

        var unfinished = NoteDeletion(config, session);

        // One that cannot be deleted leaves the others to be.
        foreach (var database in List(location.Databases)) {
            await TryAsync(async () => {
                if (!HistoryLocation.IsThere(database)) return;

                var store = open(database);

                try {
                    await store.DisableAsync(session, ct).ConfigureAwait(false);
                } finally {
                    (store as IDisposable)?.Dispose();
                }
            }).ConfigureAwait(false);
        }

        // A recorder writes its report under the same lock, and writes none once the session is disabled.
        await TryAsync(async () => {
            using var _ = LockReports(config);

            foreach (var file in List(() => HistoryLocation.IsThere(location.BlockedDirectory) ? Directory.GetFiles(location.BlockedDirectory, "*.json") : [])) {
                await TryAsync(() => {
                    if (Read(file, HistoryJsonContext.Default.HistoryBlock)?.SessionId == session) File.Delete(file);

                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);

        foreach (var file in List(() => HeldLineFiles(config))) {
            await TryAsync(() => {
                DeleteHeldLine(file, held => (SessionIds.Canonical(held) ?? held) == session);

                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        if (failed is null && unfinished is not null) {
            try {
                File.Delete(unfinished);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // Deleting it all again changes nothing.
            }
        }

        return failed;

        IReadOnlyList<string> List(Func<IReadOnlyList<string>> list) {
            try {
                return list();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                failed ??= e.Message;

                return [];
            }
        }

        async Task TryAsync(Func<Task> delete) {
            try {
                await delete().ConfigureAwait(false);
            } catch (Exception e) when (e is HistoryException or IOException or UnauthorizedAccessException or TimeoutException) {
                failed ??= e.Message;
            }
        }
    }

    static string[] HeldLineFiles(ConfigRoot config) =>
        HistoryLocation.IsThere(config.Path(HeldLines)) ? Directory.GetFiles(config.Path(HeldLines), $"{HeldLinePrefix}*.json") : [];

    static void DeleteHeldLine(string file, Func<string, bool> ofSession) {
        try {
            if (Read(file, CaptureJsonContext.Default.HeldLine)?.SessionId is { } session && ofSession(session)) File.Delete(file);
        } catch (FileNotFoundException) {
            // Its recorder let go of the line.
        }
    }

    /// <summary>Deletes what a <see cref="DeleteAsync"/> that never finished left, for the next process that can, and any line
    /// a recorder killed since held behind one that did.</summary>
    /// <returns>Each session some of which may still be there, and why.</returns>
    public static async Task<IReadOnlyList<(string Session, string Reason)>> FinishDeletionsAsync(ConfigRoot config, Func<string, ISessionHistory> open, CancellationToken ct) {
        var directory = new HistoryLocation(config).DeletingDirectory;
        var left      = new List<(string, string)>();

        foreach (var file in Directory.Exists(directory) ? Directory.GetFiles(directory) : []) {
            if (SessionIds.TryFileName(Path.GetFileName(file), out var session) && await DeleteAsync(config, session, open, ct).ConfigureAwait(false) is { } reason)
                left.Add((session, reason));
        }

        foreach (var file in HeldLineFiles(config)) {
            try {
                DeleteHeldLine(file, session => DisabledSessions.IsDisabledByPerson(session, config));
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // The next boot tries again, and the others need not wait for that.
            }
        }

        return left;
    }

    /// <summary>Has <see cref="FinishDeletionsAsync"/> delete the session should <see cref="DeleteAsync"/> not get to. For a
    /// caller that has something to wait for first.</summary>
    /// <returns>The file that says so, or null when there is no history, or it can't be said: the deletion goes ahead either
    /// way.</returns>
    public static string? NoteDeletion(ConfigRoot config, string sessionId) {
        if (!SessionIds.TryFileName(sessionId, out var name)) return null;

        var location = new HistoryLocation(config);

        try {
            if (!HistoryLocation.IsThere(location.Root) && !HistoryLocation.IsThere(location.BlockedDirectory)) return null;

            var path = Path.Combine(location.DeletingDirectory, name);
            OwnerOnlyDirectory.CreateVerified(location.DeletingDirectory);
            AtomicFile.Replace(path, "", OwnerOnly, followLink: false);

            return path;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            return null;
        }
    }

    static IDisposable LockReports(ConfigRoot config) => config.AcquireLock("history-blocked");

    /// <summary>Null for one that is damaged.</summary>
    static T? Read<T>(string file, JsonTypeInfo<T> type) where T : class {
        try {
            return JsonSerializer.Deserialize(File.ReadAllText(file), type);
        } catch (JsonException) {
            return null;
        }
    }

    public static bool IsOn => Environment.GetEnvironmentVariable(EnvVar) is "1";

    /// <summary>Keeps <paramref name="source"/>'s history with nothing sending it, until stopped or until the source is
    /// another's. What <paramref name="stamper"/> placed stays for whoever sends the lines. Once stopped it records and reports
    /// nothing, even while a call it was in has yet to come back: the source may have its next recorder by then.</summary>
    public Task KeepAsync(
            RecordingSource source, IRowStamper stamper, TimeProvider time, CapacitorServer server, Action<string> log, Func<bool> mayRecord, CancellationToken stop) =>
        HistoryRecorder.Supports(source) ? Alone(source, stamper, time, server, log, mayRecord, stop).RunAsync(stop) : Task.CompletedTask;

    /// <summary>As <see cref="KeepAsync"/>, for a source whose agent has ended: until its transcript is read to the end.</summary>
    /// <returns>Whether nothing is left to record; false when stopped first.</returns>
    public Task<bool> KeepToEndAsync(
            RecordingSource source, IRowStamper stamper, TimeProvider time, CapacitorServer server, Action<string> log, Func<bool> mayRecord, CancellationToken stop) =>
        HistoryRecorder.Supports(source) ? Alone(source, stamper, time, server, log, mayRecord, stop).RunToEndAsync(stop) : Task.FromResult(true);

    HistoryRecorder Alone(
            RecordingSource source, IRowStamper stamper, TimeProvider time, CapacitorServer server, Action<string> log, Func<bool> mayRecord, CancellationToken stop) =>
        new(source, this, new SharedRowStamper(stamper), time, server, time, log, () => mayRecord() && !stop.IsCancellationRequested);

    internal Task<HistoryIdentity?> IdentityAsync() => identity();

    /// <summary>Has a <c>kcap disable</c> under any configuration directory find the session here. What it could not find, it
    /// would call deleted, so nothing is recorded until this is said.</summary>
    internal void NoteWhereabouts(HistorySource source) {
        try {
            whereabouts.Note(source.SessionId, config);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            throw new HistoryException(HistoryBlockReason.StorageUnavailable, $"Where this session's history is kept cannot be noted: {e.Message}", e);
        }
    }

    // PublicationOnly, so that one failure to open is not the answer for good.
    internal ISessionHistory Store(HistoryIdentity owner) =>
        _stores.GetOrAdd(owner.Key, _ => new Lazy<ISessionHistory>(() => open(_location.Database(owner)), LazyThreadSafetyMode.PublicationOnly)).Value;

    /// <summary>Whether <paramref name="source"/>'s session is <paramref name="owner"/>'s to record. The first identity to
    /// record a session keeps it, so signing in as someone else never copies it into their history.</summary>
    internal bool Binds(HistorySource source, HistoryIdentity owner) {
        var path = _location.Binding(source);

        try {
            if (!File.Exists(path)) {
                OwnerOnlyDirectory.CreateVerified(Path.GetDirectoryName(path)!);

                // Complete before it has its name, and only the first to name one wins.
                var mine = $"{path}.{Guid.NewGuid():N}";
                AtomicFile.Replace(mine, owner.Key, OwnerOnly, followLink: false);

                try {
                    File.Move(mine, path, overwrite: false);
                } catch (IOException) when (File.Exists(path)) {
                    File.Delete(mine);
                }
            }

            return File.ReadAllText(path) == owner.Key;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) {
            throw new HistoryException(HistoryBlockReason.StorageUnavailable, $"Whose history this session belongs to cannot be recorded: {e.Message}", e);
        }
    }

    /// <summary>Says why a source stands still, outside any store, because a store may be what failed.</summary>
    /// <param name="generation">The caller's opening of the source, or null.</param>
    /// <param name="isOwner">Whether the source is still the caller's, or null when it cannot tell. Asked under the lock
    /// every report is made under, so a recorder that lost it leaves its successor's report alone and takes back only its
    /// own. One that cannot tell replaces no report that may be a successor's.</param>
    /// <returns>False when it could not be said, as on a full disk, and should be tried again.</returns>
    internal async Task<bool> ReportAsync(HistorySource source, int? generation, Func<Task<bool?>> isOwner, HistoryBlock? block) {
        var path = Path.Combine(_location.BlockedDirectory, $"{Name(source)}.json");

        try {
            using var _ = LockReports(config);

            var owns  = await isOwner().ConfigureAwait(false);
            var there = HistoryLocation.IsThere(path);

            if (owns is not true && there) {
                var theirs = Read(path, HistoryJsonContext.Default.HistoryBlock)?.Generation;
                if (owns is null && !(theirs <= generation)) return false;
                if (owns is false && (theirs is null || theirs != generation)) return true;
            }

            if (owns is false || block is null) {
                if (there) File.Delete(path);

                return true;
            }

            OwnerOnlyDirectory.CreateVerified(_location.BlockedDirectory);
            AtomicFile.Replace(path, JsonSerializer.Serialize(block, HistoryJsonContext.Default.HistoryBlock), OwnerOnly, followLink: false);

            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException) {
            // The recorder's log has it as well, and a full disk may leave nothing else.
            return false;
        }
    }

    /// <summary>The line redaction is held at for history, apart from the one it is held at for sending: the two are not
    /// at the same line.</summary>
    internal string HeldLine(HistorySource source) => config.Path(HeldLines, $"{HeldLinePrefix}{Name(source)}.json");

    const string HeldLines      = "held-lines";
    const string HeldLinePrefix = "history-";

    public void Dispose() {
        foreach (var store in _stores.Values)
            if (store is { IsValueCreated: true, Value: IDisposable disposable }) disposable.Dispose();
    }

    static string Name(HistorySource source) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Vendor}\n{source.SessionId}\n{source.Key}")))[..32];
}
