namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Recognises Kiro Crew's gateway by its arguments. The gateway runs every Crew chat's engine and the hooks in
/// <see cref="KiroCrewPaths.HooksDir"/>, each under a transient <c>kirocrew_sandbox_*.py</c> wrapper, so it is the
/// process whose exit ends a Crew session.
/// </summary>
public static class KiroCrewGateway {
    /// <summary>True for <c>python -m kiro_crew gateway</c> and for the <c>kirocrew gateway</c> entry point, whether
    /// it runs as its own launcher or as the script an interpreter runs.</summary>
    public static bool Is(IReadOnlyList<string> argv) {
        for (var i = 0; i + 1 < argv.Count; i++) {
            var crew = i > 0 && argv[i - 1] == "-m" ? argv[i] == "kiro_crew" : IsEntryPoint(argv[i]);
            if (crew) return argv[i + 1] == "gateway";
        }

        return false;
    }

    static bool IsEntryPoint(string arg) {
        var name = arg[(arg.LastIndexOfAny(['/', '\\']) + 1)..];

        return name.Equals("kirocrew", StringComparison.OrdinalIgnoreCase) || name.Equals("kirocrew.exe", StringComparison.OrdinalIgnoreCase);
    }
}
