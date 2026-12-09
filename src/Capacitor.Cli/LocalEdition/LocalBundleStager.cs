using System.Security.Cryptography;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalEdition;

namespace Capacitor.Cli.LocalEdition;

/// <summary>Downloads, verifies and unpacks one bundle version into <c>bin/&lt;version&gt;</c>. It never touches
/// <c>bin/current</c>: setup switches it straight away, an upgrade only once the old server is down.
///
/// <para><c>cache/</c> holds a bundle fetched ahead of an install, or the archive a stage took, until the caller calls
/// <see cref="DropCache"/> once a rollback can no longer delete what was staged: setup at its commit, an upgrade at its
/// switch. Only its archive is staged, and only when the archive's digest matches a manifest verified in this run.</para></summary>
sealed class LocalBundleStager(LocalRoot root, LocalBundleClient bundles, ECDsa manifestKey, LocalPlatform platform) {
    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    readonly LocalInstallLog _log = new(root);

    string Bin => LocalBin.Directory(root);

    public static string CacheDirectory(LocalRoot root) => Path.Combine(root.Directory, "cache");

    /// <summary>Fetches model sets from the publication this stager stages from.</summary>
    public LocalModelSetDownloader ModelSets() => new(root, bundles);

    /// <summary>Durable before it returns. A <c>bin/&lt;version&gt;</c> left by an earlier attempt is replaced, so the
    /// caller must never stage the version <c>bin/current</c> points at.</summary>
    /// <returns>The version directory, and the verified manifest it was staged from.</returns>
    public async Task<(string VersionDirectory, LocalBundleManifest Manifest)> StageAsync(string version, string stagingName,
        IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        _log.Write($"Staging {version} for {platform.Rid}");

        try {
            return await StageLoggedAsync(version, stagingName, progress, ct);
        } catch (Exception ex) {
            LogFailure(ex);
            throw;
        }
    }

    async Task<(string VersionDirectory, LocalBundleManifest Manifest)> StageLoggedAsync(string version, string stagingName,
        IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        var staging = LocalBin.StagingDir(root, stagingName);
        var rid     = platform.Rid;

        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        DurableDirectory.Ensure(staging, root.Directory, OwnerOnly);

        var (manifest, bytes, signature) = await VerifiedManifestAsync(version, rid, fromCache: true, ct);
        var archive                      = Path.Combine(staging, "archive.tar.gz");
        var versionDir                   = Path.Combine(Bin, version);

        // Once the archive leaves cache/ it always goes back: a setup rollback deletes bin/, staging included.
        try {
            if (await TakeCachedAsync(manifest, archive, ct)) {
                _log.Write($"Archive {manifest.Archive}, {manifest.Size} bytes: taken from the cache");
            } else {
                await CacheArchiveAsync(manifest, bytes, signature, progress, ct);

                if (!await TakeCachedAsync(manifest, archive, ct))
                    throw new LocalBundleException(LocalInstallFailureCode.VerificationFailed,
                        $"The downloaded {manifest.Archive} could not be taken from {CacheDirectory(root)}.");
            }

            progress.Report(new LocalInstallEvent.Verified(manifest.Sha256));
            _log.Write($"SHA-256 {manifest.Sha256} matches the manifest");

            ct.ThrowIfCancellationRequested();

            var tree = Path.Combine(staging, "tree");
            await LocalBundleUnpacker.UnpackAsync(archive, tree, ct);

            if (Directory.Exists(versionDir)) Directory.Delete(versionDir, recursive: true);

            Directory.Move(tree, versionDir);
            DurableDirectory.Sync(Bin);
        } finally {
            ReturnToCache(archive, manifest);
        }

        Directory.Delete(staging, recursive: true);
        DurableDirectory.Sync(Bin);

        progress.Report(new LocalInstallEvent.Unpacked(versionDir));
        _log.Write($"Unpacked into {versionDir}");

        return (versionDir, manifest);
    }

    /// <summary>Downloads and verifies <paramref name="version"/>'s bundle into <c>cache/</c> beside its manifest and
    /// signature, removing whatever else is there. An archive already there with the right digest is kept.</summary>
    public async Task<LocalBundleManifest> FetchAsync(string version, IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        _log.Write($"Fetching {version} for {platform.Rid}");

        try {
            return await FetchLoggedAsync(version, progress, ct);
        } catch (Exception ex) {
            LogFailure(ex);
            throw;
        }
    }

    async Task<LocalBundleManifest> FetchLoggedAsync(string version, IProgress<LocalInstallEvent> progress, CancellationToken ct) {
        var rid                          = platform.Rid;
        var (manifest, bytes, signature) = await VerifiedManifestAsync(version, rid, fromCache: false, ct);
        await CacheArchiveAsync(manifest, bytes, signature, progress, ct);

        var cache = CacheDirectory(root);

        progress.Report(new LocalInstallEvent.Verified(manifest.Sha256));
        _log.Write($"SHA-256 {manifest.Sha256} matches the manifest");

        progress.Report(new LocalInstallEvent.Fetched(version, cache));
        _log.Write($"Cached in {cache}");

        return manifest;
    }

    /// <summary>Puts the verified archive in <c>cache/</c> beside its manifest and signature, removing whatever else is
    /// there. An archive already there with the right digest is kept.</summary>
    async Task CacheArchiveAsync(LocalBundleManifest manifest, byte[] bytes, string signature, IProgress<LocalInstallEvent> progress,
        CancellationToken ct) {
        var rid          = manifest.Rid;
        var cache        = CacheDirectory(root);
        var manifestName = ManifestName(manifest.Version, rid);

        root.EnsureCreated();
        DurableDirectory.Ensure(cache, root.Directory, OwnerOnly);

        string[] keep = [manifest.Archive, manifestName, manifestName + ".sig"];
        foreach (var file in Directory.EnumerateFiles(cache).Where(f => !keep.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)).ToList())
            File.Delete(file);

        var archive = Path.Combine(cache, manifest.Archive);

        if (await MatchesAsync(archive, manifest, ct)) {
            _log.Write($"Archive {manifest.Archive}, {manifest.Size} bytes: already in the cache");
        } else {
            if (File.Exists(archive)) File.Delete(archive);

            var partial = archive + ".partial";
            if (File.Exists(partial)) File.Delete(partial);

            var url = $"{bundles.BaseUrl}/{rid}/{manifest.Archive}";
            progress.Report(new LocalInstallEvent.Downloading(url, manifest.Size));
            _log.Write($"Archive {url}, {manifest.Size} bytes: downloading");

            await bundles.DownloadAsync(manifest, partial,
                new SyncProgress<long>(received => progress.Report(new LocalInstallEvent.DownloadProgress(received, manifest.Size))), ct);

            File.Move(partial, archive);
            _log.Write("Archive downloaded");
        }

        await File.WriteAllBytesAsync(Path.Combine(cache, manifestName), bytes, ct);
        await File.WriteAllTextAsync(Path.Combine(cache, manifestName + ".sig"), signature, ct);
        DurableDirectory.Sync(cache);
    }

    /// <summary>
    /// The manifest the publication serves, or with <paramref name="fromCache"/> the one a fetch already cached for
    /// this version and rid: a prefetch has just fetched that document, and an install asking again fetches it
    /// twice. It is checked exactly as a downloaded one is, and a copy that is missing, unreadable or fails the
    /// check falls through to the publication. <c>local fetch</c> passes false: it is the fetch.
    /// </summary>
    async Task<(LocalBundleManifest Manifest, byte[] Bytes, string Signature)> VerifiedManifestAsync(string version, string rid, bool fromCache,
        CancellationToken ct) {
        if (fromCache && CachedManifest(version, rid) is { } cached) {
            try {
                var verified = Verify(cached.Bytes, cached.Signature);
                _log.Write("Manifest from the cache: signature verified");
                return verified;
            } catch (Exception ex) when (ex is LocalInstallFailure or LocalBundleException or ArgumentException) {
                _log.Write($"Manifest in {CacheDirectory(root)} does not verify ({ex.Message}); asking the publication");
            }
        }

        _log.Write($"Manifest {bundles.BaseUrl}/{rid}/{ManifestName(version, rid)}");

        try {
            var published = await bundles.FetchManifestAsync(version, rid, Verify, ct);
            _log.Write("Manifest from the publication: signature verified");
            return published;
        } catch (ArgumentException ex) {
            throw new LocalInstallFailure(LocalInstallFailureCode.InvalidArguments, ex.Message);
        }

        (LocalBundleManifest Manifest, byte[] Bytes, string Signature) Verify(byte[] bytes, string signature) =>
            (LocalBundleManifest.Verify(bytes, signature, manifestKey, version, rid), bytes, signature);
    }

    (byte[] Bytes, string Signature)? CachedManifest(string version, string rid) {
        var path = Path.Combine(CacheDirectory(root), ManifestName(version, rid));

        try {
            return (File.ReadAllBytes(path), File.ReadAllText(path + ".sig"));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    static string ManifestName(string version, string rid) => $"kcap-local-{version}-{rid}.json";

    /// <summary>Moved first and checked where it lands, so nothing can swap the file between the check and its use.</summary>
    async Task<bool> TakeCachedAsync(LocalBundleManifest manifest, string destination, CancellationToken ct) {
        var cached = Path.Combine(CacheDirectory(root), manifest.Archive);

        try {
            if (!File.Exists(cached)) return false;

            File.Move(cached, destination);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }

        if (await MatchesAsync(destination, manifest, ct)) return true;

        _log.Write($"Cached archive does not match the manifest's SHA-256 {manifest.Sha256}; downloading it again");
        File.Delete(destination);
        return false;
    }

    /// <summary>Best effort, and never in place of the failure that got here. A setup rollback deletes <c>bin/</c> but
    /// keeps <c>cache/</c>, so a retry takes the archive from there instead of downloading it again.</summary>
    void ReturnToCache(string archive, LocalBundleManifest manifest) {
        try {
            if (!File.Exists(archive)) return;

            var cache = CacheDirectory(root);
            DurableDirectory.Ensure(cache, root.Directory, OwnerOnly);
            File.Move(archive, Path.Combine(cache, manifest.Archive), overwrite: true);
            DurableDirectory.Sync(cache);
            _log.Write($"Archive {manifest.Archive} kept in {cache}");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
            _log.Write($"Archive {manifest.Archive} could not be kept in the cache: {ex.Message}");
        }
    }

    void LogFailure(Exception ex) {
        var code = ex switch {
            LocalInstallFailure failure => failure.Code.Wire(),
            LocalBundleException bundle => bundle.Code.Wire(),
            OperationCanceledException  => "cancelled",
            _                           => "unexpected",
        };
        _log.Write($"Failed ({code}): {ex.Message}");
    }

    static async Task<bool> MatchesAsync(string archive, LocalBundleManifest manifest, CancellationToken ct) {
        try {
            await using var stream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != manifest.Size) return false;

            var digest = await SHA256.HashDataAsync(stream, ct);
            return string.Equals(Convert.ToHexStringLower(digest), manifest.Sha256, StringComparison.OrdinalIgnoreCase);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    /// <summary>Best effort: a fetch still writing into it leaves it for the next stage.</summary>
    public static void DropCache(LocalRoot root) {
        try {
            if (Directory.Exists(CacheDirectory(root))) Directory.Delete(CacheDirectory(root), recursive: true);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
