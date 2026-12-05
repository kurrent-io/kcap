using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Daemon.Services;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

[NotInParallel, RunOn(OS.Windows)]
public class WindowsAgentPathEnvironmentTests {
    const string Startup = @"C:\Windows\system32;C:\Users\me\AppData\Roaming\npm";

    sealed class RegistryPaths(string? machine, string? user) {
        public string? Machine { get; set; } = machine;
        public string? User { get; set; } = user;
        public bool Unreadable { get; set; }
        public WindowsPathProbe Probe() => new(() => Machine, () => Unreadable ? throw new UnauthorizedAccessException() : User, _ => false, null);
    }

    [Test]
    public async Task A_directory_put_on_the_user_PATH_after_startup_is_searched_after_the_startup_path() {
        using var path = EnvScope.Exclusive("PATH", Startup);
        var registry = new RegistryPaths(@"C:\Windows\system32", @"C:\Users\me\AppData\Roaming\npm;C:\Users\me\.grok\bin");

        await new WindowsAgentPathEnvironment(registry.Probe(), Startup).RefreshAsync(CancellationToken.None);

        await Assert.That(Environment.GetEnvironmentVariable("PATH")).IsEqualTo($@"{Startup};C:\Users\me\.grok\bin");
    }

    [Test]
    public async Task A_directory_removed_from_the_user_PATH_leaves_but_the_startup_path_stays_whole() {
        using var path = EnvScope.Exclusive("PATH", Startup);
        var registry = new RegistryPaths(null, @"C:\Users\me\.grok\bin");
        var environment = new WindowsAgentPathEnvironment(registry.Probe(), Startup);

        await environment.RefreshAsync(CancellationToken.None);
        registry.User = @"C:\Tools";
        await environment.RefreshAsync(CancellationToken.None);

        await Assert.That(Environment.GetEnvironmentVariable("PATH")).IsEqualTo($@"{Startup};C:\Tools");
    }

    [Test]
    public async Task An_unreadable_registry_keeps_the_last_PATH() {
        using var path = EnvScope.Exclusive("PATH", Startup);
        var registry = new RegistryPaths(null, @"C:\Users\me\.grok\bin");
        var environment = new WindowsAgentPathEnvironment(registry.Probe(), Startup);

        await environment.RefreshAsync(CancellationToken.None);
        registry.Unreadable = true;
        await Assert.That(() => environment.RefreshAsync(CancellationToken.None)).Throws<UnauthorizedAccessException>();

        await Assert.That(Environment.GetEnvironmentVariable("PATH")).IsEqualTo($@"{Startup};C:\Users\me\.grok\bin");
    }

    [Test]
    public async Task A_registry_with_no_PATH_left_takes_the_additions_back_out() {
        using var path = EnvScope.Exclusive("PATH", Startup);
        var registry = new RegistryPaths(null, @"C:\Users\me\.grok\bin");
        var environment = new WindowsAgentPathEnvironment(registry.Probe(), Startup);

        await environment.RefreshAsync(CancellationToken.None);
        registry.User = null;
        await environment.RefreshAsync(CancellationToken.None);

        await Assert.That(Environment.GetEnvironmentVariable("PATH")).IsEqualTo(Startup);
    }

    [Test]
    public async Task Merging_skips_directories_already_searched_and_entries_a_launch_could_resolve_relative_to_its_repository() {
        var merged = WindowsAgentPathEnvironment.Merged(Startup,
            @"c:\users\me\appdata\roaming\npm\;""C:\Program Files\Agent"";%NVM_HOME%;C:\Tools\%MISSING%\bin;bin;C:\Users\me\.grok\bin;C:\Users\me\.grok\bin");

        await Assert.That(merged).IsEqualTo($@"{Startup};C:\Program Files\Agent;C:\Users\me\.grok\bin");
    }

    [Test]
    public async Task An_entry_that_would_take_the_PATH_past_what_cmd_reads_is_skipped() {
        var startup = @"C:\" + new string('a', 8180);

        var merged = WindowsAgentPathEnvironment.Merged(startup, @"C:\" + new string('c', 20) + @";C:\b");

        await Assert.That(merged).IsEqualTo($@"{startup};C:\b");
    }
}
