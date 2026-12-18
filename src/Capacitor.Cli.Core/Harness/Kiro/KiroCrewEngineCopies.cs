namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// kcap's own copies of Kiro Crew's engine, a folder per version. Crew's Windows installer closes every process
/// that runs from Crew's folder and gives up when one comes back, so an agent running there blocks Crew's updates.
/// </summary>
public sealed class KiroCrewEngineCopies(string root) {
    readonly Lock _gate = new();

    /// <summary>The copy of this engine, made on first use. Copies of other versions go once nothing runs from them.</summary>
    public KiroCrewEngine GetOrCreate(KiroCrewEngine engine) {
        var folder = Path.Combine(root, Path.GetFileName(engine.Folder));

        lock (_gate) {
            var copy = KiroCrewEngine.Read(folder) ?? Create(engine, folder);
            foreach (var other in Directory.GetDirectories(root).Where(other => other != folder)) TryDelete(other);

            return copy;
        }
    }

    static KiroCrewEngine Create(KiroCrewEngine engine, string folder) {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);

        // Copied under another name first, so a folder named for a version is always whole.
        var partial = Path.Combine(Path.GetDirectoryName(folder)!, $".{Path.GetFileName(folder)}-{Guid.NewGuid():N}");
        try {
            foreach (var file in Directory.EnumerateFiles(engine.Folder, "*", SearchOption.AllDirectories)) {
                var target = Path.Combine(partial, Path.GetRelativePath(engine.Folder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }

            Directory.Move(partial, folder);
        } catch {
            TryDelete(partial);
            throw;
        }

        return KiroCrewEngine.Read(folder) ?? throw new IOException($"The copy of Kiro Crew's engine at {folder} cannot run.");
    }

    static void TryDelete(string folder) {
        try {
            // Windows refuses to delete a running program, which stops this before the scripts it still loads.
            if (KiroCrewEngine.Read(folder) is { } engine) File.Delete(engine.NodePath);
            Directory.Delete(folder, recursive: true);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
