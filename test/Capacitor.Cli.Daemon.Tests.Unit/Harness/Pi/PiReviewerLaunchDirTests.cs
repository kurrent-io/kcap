using System.Runtime.Versioning;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Pi;
using Capacitor.Cli.Daemon.Harness.Pi;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Pi;

public class PiReviewerLaunchDirTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task Create_writes_every_file_and_the_sessions_directory() {
        var paths = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{\"root\":\"/w\"}");

        await Assert.That(File.ReadAllText(paths.Extension)).IsEqualTo(PiReviewerExtension.Content);
        await Assert.That(File.ReadAllText(paths.Manifest)).IsEqualTo("{\"root\":\"/w\"}");
        await Assert.That(File.ReadAllText(paths.SystemPrompt)).IsEqualTo(PiReviewerSystemPrompt.Text);
        await Assert.That(Directory.Exists(paths.Sessions)).IsTrue();
        await Assert.That(paths.Ready).IsEqualTo(Path.Combine(paths.Dir, PiReviewerExtension.ReadyFileName));
        await Assert.That(File.Exists(paths.Ready)).IsFalse();
    }

    [Test]
    public async Task The_directory_and_the_manifest_are_owner_only() {
        var paths = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{}");

        if (OperatingSystem.IsWindows()) {
            foreach (var dir in new[] { PiReviewerLaunchDir.RootFor(Tmp.Path), paths.Dir, paths.Sessions })
                await Assert.That(OwnerOnlyDirectory.Violation(dir)).IsNull();
            await Assert.That(WindowsAcl.Identities(paths.Manifest)).IsEquivalentTo(WindowsAcl.OwnerOnly);
        } else {
            await Assert.That(File.GetUnixFileMode(paths.Dir))
                .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await Assert.That(File.GetUnixFileMode(paths.Manifest))
                .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test, RunOn(OS.Windows), SupportedOSPlatform("windows")]
    public async Task A_reused_launch_replaces_files_with_explicit_grants() {
        var old = PiReviewerLaunchDir.Create(Tmp.Path, "epoch", "agent", "{}");
        WindowsAcl.GrantUsersReadOnFile(old.Manifest);
        await Assert.That(WindowsAcl.Identities(old.Manifest)).Contains(WindowsAcl.Users.Value);

        var fresh = PiReviewerLaunchDir.Create(Tmp.Path, "epoch", "agent", "{}");
        foreach (var file in Directory.EnumerateFiles(fresh.Dir))
            await Assert.That(WindowsAcl.Identities(file)).IsEquivalentTo(WindowsAcl.OwnerOnly);
    }

    [Test, RunOn(OS.Windows), SupportedOSPlatform("windows")]
    public async Task Neither_creation_nor_cleanup_follows_a_junction_at_the_launch_root() {
        var target = Tmp.CreateDir("outside");
        var name = PiReviewerLaunchDir.NameFor("old", "agent");
        var marker = Tmp.CreateFile(["outside", name, "keep.txt"], "keep");
        WindowsJunction.Create(PiReviewerLaunchDir.RootFor(Tmp.Path), target);

        PiReviewerLaunchDir.SweepStale(Tmp.Path, "current");
        await Assert.That(File.Exists(marker)).IsTrue();
        var error = Assert.Throws<InvalidOperationException>(
            () => PiReviewerLaunchDir.Create(Tmp.Path, "old", "agent", "{}"));
        await Assert.That(error.Message).StartsWith("pi_reviewer_launch_dir_not_owner_only");
        await Assert.That(File.Exists(marker)).IsTrue();
    }

    [Test]
    public async Task Create_refuses_a_launch_root_left_group_or_other_readable() {
        Skip.Unless(!OperatingSystem.IsWindows(), "Unix file modes.");
        var root = PiReviewerLaunchDir.RootFor(Tmp.Path);
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead);

        var ex = Assert.Throws<InvalidOperationException>(
            () => PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{}"));

        await Assert.That(ex.Message).StartsWith("pi_reviewer_launch_dir_not_owner_only");
    }

    [Test]
    public async Task A_refused_create_leaves_no_launch_dir_behind() {
        // An unpaired surrogate cannot be UTF-8 encoded, so the manifest write inside the
        // all-or-nothing block throws without any filesystem trickery.
        await Assert.ThrowsAsync<EncoderFallbackException>(() => {
            PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "\uD800");
            return Task.CompletedTask;
        });

        var dir = Path.Combine(
            PiReviewerLaunchDir.RootFor(Tmp.Path), PiReviewerLaunchDir.NameFor("epoch1", "agent-1"));
        await Assert.That(Directory.Exists(dir)).IsFalse();
    }

    [Test]
    public async Task Create_replaces_a_leftover_directory_of_the_same_name() {
        var first = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{}");
        File.WriteAllText(first.Ready, "stale");

        var second = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{}");

        await Assert.That(File.Exists(second.Ready)).IsFalse();
    }

    [Test]
    public async Task Delete_removes_the_directory_and_refuses_a_path_outside_the_root() {
        var paths   = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "agent-1", "{}");
        var outside = Directory.CreateDirectory(Path.Combine(Tmp.Path, "not-a-launch-dir")).FullName;

        PiReviewerLaunchDir.Delete(paths.Dir, Tmp.Path);
        PiReviewerLaunchDir.Delete(outside, Tmp.Path);

        await Assert.That(Directory.Exists(paths.Dir)).IsFalse();
        await Assert.That(Directory.Exists(outside)).IsTrue();
    }

    [Test]
    public async Task SweepStale_removes_other_epochs_and_keeps_the_current_one() {
        var old   = PiReviewerLaunchDir.Create(Tmp.Path, "epochOld", "agent-1", "{}");
        var live  = PiReviewerLaunchDir.Create(Tmp.Path, "epochNow", "agent-2", "{}");

        PiReviewerLaunchDir.SweepStale(Tmp.Path, "epochNow");

        await Assert.That(Directory.Exists(old.Dir)).IsFalse();
        await Assert.That(Directory.Exists(live.Dir)).IsTrue();
    }

    [Test]
    public async Task A_launch_id_cannot_escape_the_root() {
        var paths = PiReviewerLaunchDir.Create(Tmp.Path, "epoch1", "../../evil", "{}");

        await Assert.That(Path.GetFullPath(paths.Dir))
            .StartsWith(Path.GetFullPath(PiReviewerLaunchDir.RootFor(Tmp.Path)) + Path.DirectorySeparatorChar);
    }
}
