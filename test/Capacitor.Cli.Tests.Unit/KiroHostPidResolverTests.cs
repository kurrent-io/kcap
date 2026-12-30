namespace Capacitor.Cli.Tests.Unit;

/// <summary>
/// Which process a Kiro hook's watcher follows. A Crew chat ends with Crew's gateway, never with the sandbox wrapper
/// or shell a hook runs under, which exit with the hook and would leave the watcher following a dead process.
/// </summary>
public class KiroHostPidResolverTests {
    public static IEnumerable<Func<((int pid, int ppid, string comm, string[] argv)[] Table, int? Expected)>> Ancestries() {
        // Headless Crew on Linux, run by systemd: the hook runs from the gateway through a sandbox wrapper.
        yield return () => ([
            (1603847, 1603840, "sh", ["/bin/sh", "-c", "/home/tony/.kiro/hooks/kcap.sh"]),
            (1603840, 1602630, "python3.12", ["/home/tony/.kiro/crew-venv/bin/python3.12", "-I", "-S", "/home/tony/.kiro/crew/run/kirocrew_sandbox_1602630_n5vovxyn.py", "/bin/sh", "-c", "/home/tony/.kiro/hooks/kcap.sh"]),
            (1602630, 1, "kirocrew", ["/home/tony/.kiro/crew-venv/bin/python3.12", "/home/tony/.kiro/crew-venv-current/bin/kirocrew", "gateway", "--no-open"]),
        ], 1602630);
        // Crew desktop on macOS: the gateway is a module run by the app's interpreter.
        yield return () => ([
            (900, 800, "sh", ["/bin/sh", "-c", "/Users/x/.kiro/hooks/kcap.sh"]),
            (800, 700, "python3.12", ["/Users/x/.kiro/crew-venv/bin/python3.12", "-I", "-S", "/Users/x/.kiro/crew/run/kirocrew_sandbox_700_abcd1234.py", "/bin/sh", "-c", "/Users/x/.kiro/hooks/kcap.sh"]),
            (700, 600, "python3.12", ["/Applications/KiroCrew.app/Contents/Resources/python/bin/python3.12", "-s", "-P", "-m", "kiro_crew", "gateway", "--no-open", "--port", "5476"]),
            (600, 1, "KiroCrew", ["/Applications/KiroCrew.app/Contents/MacOS/KiroCrew"]),
        ], 700);
        // Windows: command hooks run through cmd, under the module form or the pip launcher with its interpreter.
        yield return () => ([
            (900, 800, "cmd.exe", ["cmd", "/c", @"C:\Users\x\.kiro\hooks\kcap.cmd"]),
            (800, 700, "python.exe", [@"C:\Users\x\.kiro\crew-venv\Scripts\python.exe", "-I", "-S", @"C:\Users\x\.kiro\crew\run\kirocrew_sandbox_700_abcd1234.py", "cmd", "/c", @"C:\Users\x\.kiro\hooks\kcap.cmd"]),
            (700, 600, "python.exe", [@"C:\Users\x\AppData\Local\KiroCrew\python\python.exe", "-s", "-P", "-m", "kiro_crew", "gateway", "--no-open"]),
            (600, 1, "KiroCrew.exe", [@"C:\Users\x\AppData\Local\Programs\KiroCrew\KiroCrew.exe"]),
        ], 700);
        yield return () => ([
            (900, 700, "cmd.exe", ["cmd", "/c", @"C:\Users\x\.kiro\hooks\kcap.cmd"]),
            (700, 600, "python.exe", [@"C:\Users\x\.kiro\crew-venv\Scripts\python.exe", @"C:\Users\x\.kiro\crew-venv\Scripts\kirocrew.exe", "gateway", "--no-open"]),
            (600, 1, "kirocrew.exe", [@"C:\Users\x\.kiro\crew-venv\Scripts\kirocrew.exe", "gateway", "--no-open"]),
        ], 700);
        // A plain Kiro session, and a hook its engine runs under Crew: the nearest kiro-cli.
        yield return () => ([
            (900, 500, "sh", ["/bin/sh", "-c", "kcap kiro-hook agentSpawn"]),
            (500, 400, "kiro-cli", ["kiro-cli", "chat"]),
            (400, 1, "-zsh", ["-zsh"]),
        ], 500);
        yield return () => ([
            (900, 500, "sh", ["/bin/sh", "-c", "kcap kiro-hook agentSpawn"]),
            (500, 450, "kiro-cli", ["/home/x/.local/bin/kiro-cli", "acp", "--agent-engine", "v3"]),
            (450, 300, "python3.12", ["/home/x/.kiro/crew-venv/bin/python3.12", "-I", "-S", "/home/x/.kiro/crew/run/kirocrew_sandbox_300_zz.py", "/home/x/.local/bin/kiro-cli", "acp"]),
            (300, 1, "kirocrew", ["/home/x/.kiro/crew-venv/bin/python3.12", "/home/x/.kiro/crew-venv-current/bin/kirocrew", "gateway", "--no-open"]),
        ], 500);
        // Neither: another Crew command, a wrapper whose gateway cannot be read, and an unrelated chain.
        yield return () => ([
            (900, 300, "sh", ["/bin/sh", "-c", "x"]),
            (300, 1, "kirocrew", ["/home/x/.kiro/crew-venv/bin/python3.12", "/home/x/.kiro/crew-venv-current/bin/kirocrew", "service", "install"]),
        ], null);
        yield return () => ([
            (900, 800, "sh", ["/bin/sh", "-c", "x"]),
            (800, 700, "python3.12", ["/home/x/.kiro/crew-venv/bin/python3.12", "-I", "-S", "/home/x/.kiro/crew/run/kirocrew_sandbox_700_ab.py", "/bin/sh", "-c", "x"]),
        ], null);
        yield return () => ([
            (900, 800, "sh", ["/bin/sh", "-c", "x"]),
            (800, 1, "python3", ["python3", "-m", "gateway", "kiro_crew"]),
        ], null);
    }

    [Test]
    [MethodDataSource(nameof(Ancestries))]
    public async Task A_Kiro_hook_follows_kiro_cli_or_the_Crew_gateway_never_the_hook_wrapper(
            (int pid, int ppid, string comm, string[] argv)[] table, int? expected) {
        var lookup = ProcTable.Of([..table.Select(r => (r.pid, r.ppid, r.comm))]);

        IReadOnlyList<string> ArgvOf(int pid) => table.FirstOrDefault(r => r.pid == pid).argv ?? [];

        await Assert.That(ProcessHelpers.ResolveKiroHostPid(table[0].pid, lookup, ArgvOf)).IsEqualTo(expected);
    }
}
