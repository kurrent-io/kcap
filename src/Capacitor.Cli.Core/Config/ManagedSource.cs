using System.Collections.Concurrent;
using System.Diagnostics;

namespace Capacitor.Cli.Core.Config;

/// <summary>
/// Where device management puts the settings it owns: <c>managed.json</c>, whose keys mirror
/// <c>config.json</c>, and on macOS a configuration profile in the <see cref="MacDomain"/> domain.
/// Every location is writable only by an administrator, and none has an environment override: a
/// user who could redirect it could unmanage their own machine.
/// </summary>
public sealed class ManagedSource {
    public const string FileName  = "managed.json";
    public const string MacDomain = "io.kurrent.kcap.managed";

    // Every config read loads these afresh, so a command would otherwise repeat the warning once per read.
    static readonly ConcurrentDictionary<string, bool> Warned = new();

    readonly string?   _file;
    readonly string[]  _profiles;

    ManagedSource(string? file, string[] profiles) {
        _file     = file;
        _profiles = profiles;
    }

    /// <summary>No managed settings: every value is the user's own.</summary>
    public static readonly ManagedSource None = new(null, []);

    /// <summary>A <c>managed.json</c> at <paramref name="file"/>, and configuration profiles exported as
    /// plists at <paramref name="profiles"/>, later ones winning.</summary>
    public static ManagedSource At(string file, params string[] profiles) => new(file, profiles);

    /// <summary>This machine's locations.</summary>
    public static ManagedSource System { get; } = ForPlatform();

    static ManagedSource ForPlatform() {
        if (OperatingSystem.IsWindows()) {
            // The known folder, not %ProgramData%: a user can repoint the variable and so hide or forge managed settings.
#pragma warning disable RS0030 // the machine-wide folder, not a home directory: there is no UserHome for it
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) is { Length: > 0 } pd ? pd : @"C:\ProgramData";
#pragma warning restore RS0030
            return new(Path.Join(programData, "kcap", FileName), []);
        }

        if (OperatingSystem.IsMacOS()) {
            const string managedPreferences = "/Library/Managed Preferences";
            var          user               = Environment.UserName;

            // A device profile, then a user-scoped one: both are installed by the management agent
            // under a root-owned directory.
            return new(
                Path.Join("/Library/Application Support/kcap", FileName),
                [
                    Path.Join(managedPreferences, MacDomain + ".plist"),
                    Path.Join(managedPreferences, user, MacDomain + ".plist")
                ]
            );
        }

        return new(Path.Join("/etc/kcap", FileName), []);
    }

    /// <summary>The managed settings as they stand now. A source that cannot be read is skipped with a
    /// warning on stderr rather than failing the command.</summary>
    public ManagedSettings Load() {
        var settings = ManagedSettings.None;

        if (_file is not null && File.Exists(_file))
            settings = settings.Then(Read(_file, () => File.ReadAllText(_file)));

        foreach (var plist in _profiles) {
            if (File.Exists(plist))
                settings = settings.Then(Read(plist, () => PlistAsJson(plist)));
        }

        return settings;
    }

    static ManagedSettings Read(string origin, Func<string?> read) {
        try {
            if (read() is { } json && ManagedSettings.TryParse(json, origin, out var parsed)) return parsed;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                        or global::System.ComponentModel.Win32Exception) {
            // Reported below.
        }

        if (!Warned.TryAdd(origin, true)) return ManagedSettings.None;

        try {
            Console.Error.WriteLine($"Warning: ignoring managed settings at {origin}: it could not be read as a JSON object of config.json keys.");
        } catch {
            /* best effort */
        }

        return ManagedSettings.None;
    }

    /// <summary>Configuration profiles are usually binary plists; <c>plutil</c> ships with every macOS. It goes
    /// through XML, because its JSON output refuses a whole list holding a date or data value.</summary>
    static string? PlistAsJson(string plist) {
        var psi = new ProcessStartInfo("/usr/bin/plutil") {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };
        foreach (var arg in new[] { "-convert", "xml1", "-o", "-", plist }) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return null;

        var stdout = proc.StandardOutput.ReadToEndAsync();
        _ = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(5000)) return null;

        return proc.ExitCode == 0 ? PlistJson.FromXml(stdout.GetAwaiter().GetResult())?.ToJsonString() : null;
    }
}
