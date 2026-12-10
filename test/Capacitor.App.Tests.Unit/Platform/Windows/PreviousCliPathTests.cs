using Capacitor.App.Platform.Windows;

namespace Capacitor.App.Tests.Unit.Platform.Windows;

/// <summary>An install whose CLI sits in <c>bin</c> keeps <c>current\kcap.exe</c> standing as a link to it, and
/// leaves a file that is there for any other reason alone.</summary>
public class PreviousCliPathTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static string Previous(string app) => Path.Combine(app, "kcap.exe");

    static Func<string, string, bool> Copies => (existing, link) => {
        File.Copy(existing, link);
        return true;
    };

    static Func<string, string, bool> Never => (_, _) => throw new InvalidOperationException("nothing to link");

    [Test]
    public async Task The_old_path_is_created_when_only_bin_ships_the_cli() {
        var app  = Tmp.CreateDir("app").Path;
        Tmp.CreateFile("app/bin/kcap.exe", "cli");

        PreviousCliPath.Restore(app, Copies, _ => { });

        await Assert.That(File.ReadAllText(Previous(app))).IsEqualTo("cli");
    }

    [Test]
    public async Task An_existing_file_at_the_old_path_is_left_alone() {
        var app   = Tmp.CreateDir("app").Path;
        Tmp.CreateFile("app/bin/kcap.exe", "cli");
        var there = Tmp.CreateFile("app/kcap.exe", "theirs");

        PreviousCliPath.Restore(app, Never, _ => { });

        await Assert.That(File.ReadAllText(there)).IsEqualTo("theirs");
    }

    [Test]
    public async Task Without_the_bin_copy_nothing_is_written() {
        var app = Tmp.CreateDir("app").Path;
        Tmp.CreateDir("app", "bin");

        PreviousCliPath.Restore(app, Never, _ => { });

        await Assert.That(File.Exists(Previous(app))).IsFalse();
    }

    [Test]
    public async Task A_filesystem_that_refuses_the_link_is_a_warning_not_a_failed_install() {
        var app = Tmp.CreateDir("app").Path;
        Tmp.CreateFile("app/bin/kcap.exe", "cli");
        List<string> warnings = [];

        PreviousCliPath.Restore(app, (_, _) => false, warnings.Add);

        await Assert.That(File.Exists(Previous(app))).IsFalse();
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0]).Contains("kcap.exe");
    }

    /// <summary>The real hard link, so the interop takes the argument order Windows does.</summary>
    [Test]
    public async Task The_old_path_is_the_same_file_on_windows() {
        Skip.When(!OperatingSystem.IsWindows(), "CreateHardLinkW is Win32");
        var app  = Tmp.CreateDir("app").Path;
        var real = Tmp.CreateFile("app/bin/kcap.exe", "cli");

        PreviousCliPath.Restore(app, warn: _ => { });

        await Assert.That(File.Exists(Previous(app))).IsTrue();
        await Assert.That(File.ReadAllText(Previous(app))).IsEqualTo("cli");
        await Assert.That(new FileInfo(Previous(app)).Length).IsEqualTo(new FileInfo(real).Length);
    }
}
