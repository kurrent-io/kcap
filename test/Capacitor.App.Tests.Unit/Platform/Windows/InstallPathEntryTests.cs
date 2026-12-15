using System.Runtime.Versioning;
using Capacitor.App.Platform.Windows;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.App.Tests.Unit.Platform.Windows;

/// <summary>The installer puts this install's CLI folder on the user PATH before any window opens, once, and
/// without starting a login shell: nothing else in the install path writes that entry.</summary>
[SupportedOSPlatform("windows")]
public class InstallPathEntryTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class FakePathStore(string? initial = null) : IUserPathStore {
        public string? Value = initial;
        public int Writes;
        public Exception? Failure;

        public string? Read() => Failure is null ? Value : throw Failure;

        public void Append(string directory) {
            Writes++;
            Value = Value is null ? directory : Value + ";" + directory;
        }

        public void Replace(string path) {
            Writes++;
            Value = path;
        }
    }

    (string App, FakePathStore Store, FakeLoginShellProbe Probe, List<string> Warnings) Fixture(string? path = null) {
        var app = Tmp.CreateDir("app").Path;
        Tmp.CreateDir("app", "bin");
        var store = new FakePathStore(path);
        var probe = new FakeLoginShellProbe();
        List<string> warnings = [];

        InstallPathEntry.Add(app, new WindowsUserPathInstaller(store, probe), warnings.Add);
        return (app, store, probe, warnings);
    }

    [Test]
    public async Task The_cli_folder_goes_first_and_a_second_run_writes_nothing() {
        var (app, store, probe, warnings) = Fixture(@"C:\Windows");

        await Assert.That(store.Value).IsEqualTo($@"{Tmp.PathTo("app", "bin")};C:\Windows");
        await Assert.That(store.Writes).IsEqualTo(1);
        await Assert.That(probe.KcapOnPathForceRefreshCallCount).IsEqualTo(0);
        await Assert.That(warnings).IsEmpty();

        var before = store.Value;
        InstallPathEntry.Add(app, new WindowsUserPathInstaller(store, probe), warnings.Add);

        await Assert.That(store.Value).IsEqualTo(before);
        await Assert.That(store.Writes).IsEqualTo(1);
    }

    /// An entry already on PATH is neither duplicated nor moved: an update must not reorder a user's PATH.
    [Test]
    public async Task An_entry_already_present_is_not_duplicated_nor_moved() {
        var (_, store, _, _) = Fixture($@"C:\Windows;{Tmp.PathTo("app", "bin")};C:\Tools");

        await Assert.That(store.Value).IsEqualTo($@"C:\Windows;{Tmp.PathTo("app", "bin")};C:\Tools");
        await Assert.That(store.Writes).IsEqualTo(0);
    }

    /// Another install's CLI folder on the same PATH is not this install's to remove or replace: both stand.
    [Test]
    public async Task Another_install_s_entry_is_left_where_it_is() {
        var (_, store, _, _) = Fixture(@"C:\Program Files\kcap\bin");

        await Assert.That(store.Value).IsEqualTo($@"{Tmp.PathTo("app", "bin")};C:\Program Files\kcap\bin");
    }

    [Test]
    public async Task A_store_that_refuses_the_write_is_a_warning_not_a_failed_install() {
        var app = Tmp.CreateDir("app").Path;
        Tmp.CreateDir("app", "bin");
        var store = new FakePathStore { Failure = new UnauthorizedAccessException("denied") };
        List<string> warnings = [];

        InstallPathEntry.Add(app, new WindowsUserPathInstaller(store, new FakeLoginShellProbe()), warnings.Add);

        await Assert.That(store.Writes).IsEqualTo(0);
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0]).Contains("could not put");
        await Assert.That(warnings[0]).Contains("denied");
    }
}
