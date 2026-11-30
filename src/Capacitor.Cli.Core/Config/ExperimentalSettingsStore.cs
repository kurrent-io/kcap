using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Core.Config;

/// <summary>
/// <c>experimental.json</c>: <c>{ "&lt;profile&gt;": { "&lt;feature-id&gt;": true|false }, "/app": { ... } }</c>.
/// Desktop-only features apply to the whole app, so they live in <see cref="AppSection"/>; every other
/// feature is saved per profile. Unknown profiles and ids are kept on write, and an unparseable file is
/// never overwritten.
/// </summary>
/// <remarks>Desktop-only features used to be saved per profile. Until the app section exists, they read
/// from the profile asked about; the first write to it, or <see cref="AdoptAppWideAsync"/>, copies that
/// profile's values in, so switching profile afterwards no longer changes them.</remarks>
public sealed class ExperimentalSettingsStore(ConfigRoot root) {
    public const string FileName = "experimental.json";

    /// <summary>The section for features that apply to the whole app. No profile can have this name:
    /// profile names are file names, which cannot contain a '/'.</summary>
    public const string AppSection = "/app";

    public string Path { get; } = root.Path(FileName);

    /// <summary>The one definition of whether the file changed since an earlier read: compare this with
    /// the fingerprint taken before that read. Costs one stat and never reads the file.</summary>
    public ExperimentalSettingsFingerprint Fingerprint() {
        var file = new FileInfo(Path);
        return file.Exists ? new(true, file.LastWriteTimeUtc, file.Length) : new(false, default, 0);
    }

    public ExperimentalSettingsRead Load(string profile) {
        var (document, problem) = ReadDocument();
        if (problem is not null) return new(false, ExperimentalSettingsRead.Empty.Features, problem);

        var features = new Dictionary<string, bool>();
        var app = document[AppSection] as JsonObject;
        Copy(document[profile] as JsonObject, id => app is null || !IsAppWide(id));
        Copy(app, IsAppWide);

        return new(true, features, null) { AppWide = app is not null };

        void Copy(JsonObject? section, Func<string, bool> belongs) {
            if (section is null) return;
            foreach (var (id, value) in section) {
                if (belongs(id) && value is JsonValue v && v.TryGetValue<bool>(out var on))
                    features[id] = on;
            }
        }
    }

    /// <summary>Whether a feature is saved once for the app rather than per profile.</summary>
    public static bool IsAppWide(string featureId) => ExperimentalFeatures.Find(featureId)?.DesktopAppOnly == true;

    /// <summary>Copies <paramref name="profile"/>'s desktop-only switches into the app section if it does
    /// not exist yet. The desktop app calls this at startup with the profile it opened on.</summary>
    /// <returns>False when the file is unreadable and was left untouched.</returns>
    public Task<bool> AdoptAppWideAsync(string profile, CancellationToken ct) =>
        Task.Run(() => {
            using var _ = root.AcquireLock(FileName);

            var (document, problem) = ReadDocument();
            if (problem is not null) return false;
            if (document[AppSection] is JsonObject) return true;
            // With nothing saved for a desktop-only feature anywhere, no profile's value could leak in later.
            if (!document.Any(entry => entry.Value is JsonObject section && section.Any(f => IsAppWide(f.Key)))) return true;

            AppSectionOf(document, profile);
            Write(document);

            return true;
        }, ct);

    /// <returns>False when the file is unreadable and was left untouched.</returns>
    /// <remarks>The lock wait (up to 10 s) and the file I/O run on the thread pool, so a UI thread can call this.</remarks>
    public Task<bool> SetAsync(string profile, string featureId, bool enabled, CancellationToken ct) =>
        Task.Run(() => Set(profile, featureId, enabled), ct);

    bool Set(string profile, string featureId, bool enabled) {
        using var _ = root.AcquireLock(FileName);

        var (document, problem) = ReadDocument();
        if (problem is not null) return false;

        JsonObject section;
        if (IsAppWide(featureId)) {
            section = AppSectionOf(document, profile);
        } else if (document[profile] is JsonObject existing) {
            section = existing;
        } else {
            section = new JsonObject();
            document[profile] = section;
        }
        section[featureId] = enabled;

        Write(document);

        return true;
    }

    /// <summary>The app section, created from <paramref name="profile"/>'s desktop-only switches when missing.</summary>
    static JsonObject AppSectionOf(JsonObject document, string profile) {
        if (document[AppSection] is JsonObject app) return app;

        app = new JsonObject();
        if (document[profile] is JsonObject section)
            foreach (var (id, value) in section) {
                if (IsAppWide(id) && value is JsonValue v && v.TryGetValue<bool>(out var on))
                    app[id] = on;
            }
        document[AppSection] = app;

        return app;
    }

    void Write(JsonObject document) {
        Directory.CreateDirectory(root.Directory);
        // Windows refuses File.Move over a file any reader holds open; this rename gets past one that
        // shares delete, as ReadDocument's does, and the daemon's watcher and the app re-read it.
        AtomicFile.Replace(Path, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    (JsonObject Document, string? Problem) ReadDocument() {
        string text;
        try {
            if (!File.Exists(Path)) return (new JsonObject(), null);
            text = File.ReadAllTextShared(Path);
        } catch (IOException e) {
            return (new JsonObject(), $"{FileName} could not be read: {e.Message}");
        } catch (UnauthorizedAccessException e) {
            return (new JsonObject(), $"{FileName} could not be read: {e.Message}");
        }

        if (string.IsNullOrWhiteSpace(text)) return (new JsonObject(), $"{FileName} is empty");

        try {
            // A JsonObject with a duplicate key parses, then throws ArgumentException on first access.
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) is JsonObject obj
                ? (obj, null)
                : (new JsonObject(), $"{FileName} is not a JSON object");
        } catch (JsonException e) {
            return (new JsonObject(), $"{FileName} is not valid JSON: {e.Message}");
        }
    }
}
