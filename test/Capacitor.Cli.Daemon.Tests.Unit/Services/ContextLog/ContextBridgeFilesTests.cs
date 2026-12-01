using System.Runtime.Versioning;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Services.ContextLog;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services.ContextLog;

public class ContextBridgeFilesTests {
    const string Url = "http://127.0.0.1:4321/0123456789abcdef0123456789abcdef";

    [TempDir] public required TempDir Tmp { get; init; }

    /// A harness that restarts its MCP servers, or an ACP reconnect, respawns the context server on the same file; only the
    /// daemon's retire of the agent removes it.
    [Test]
    public async Task The_bridge_file_stays_readable_until_the_daemon_deletes_it() {
        var path = ContextBridgeFiles.Write(Tmp.Path, Url);

        await Assert.That(ContextBridgeFile.Read(path)).IsEqualTo(Url);
        await Assert.That(ContextBridgeFile.Read(path)).IsEqualTo(Url);

        ContextBridgeFiles.Delete(path);

        await Assert.That(ContextBridgeFile.Read(path)).IsNull();
    }

    [Test, ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task The_file_and_its_directory_are_owner_only() {
        var path = ContextBridgeFiles.Write(Tmp.Path, Url);

        await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await Assert.That(File.GetUnixFileMode(Path.GetDirectoryName(path)!))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Test, ExcludeOn(OS.Windows)]
    [UnsupportedOSPlatform("windows")]
    public async Task An_existing_directory_is_narrowed_to_its_owner() {
        var dir = Path.Combine(Tmp.Path, "context-bridge");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, (UnixFileMode)0b111_101_101);

        ContextBridgeFiles.Write(Tmp.Path, Url);

        await Assert.That(File.GetUnixFileMode(dir))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Test]
    public async Task Two_launches_get_two_unguessable_names() {
        var first  = ContextBridgeFiles.Write(Tmp.Path, Url);
        var second = ContextBridgeFiles.Write(Tmp.Path, Url);

        await Assert.That(first).IsNotEqualTo(second);
        await Assert.That(Path.GetFileName(first)).Matches("^[0-9a-f]{32}\\.url$");
        await Assert.That(Path.GetFileName(second)).Matches("^[0-9a-f]{32}\\.url$");
        await Assert.That(Path.GetDirectoryName(first)).IsEqualTo(Path.Combine(Tmp.Path, "context-bridge"));
    }

    [Test]
    public async Task Delete_removes_the_file_and_tolerates_one_already_gone() {
        var path = ContextBridgeFiles.Write(Tmp.Path, Url);

        ContextBridgeFiles.Delete(path);
        ContextBridgeFiles.Delete(path);

        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task Leftovers_from_an_earlier_run_are_swept_at_start() {
        var leftover = ContextBridgeFiles.Write(Tmp.Path, Url);
        var config   = ContextServerConfigFiles.WriteClaude(
            ContextServerLaunch.For(Tmp.Path, leftover, [ContextServerWire.ReadLog]), "kcap");

        ContextBridgeFiles.DeleteLeftovers(Tmp.Path);
        ContextServerConfigFiles.DeleteLeftovers(Tmp.Path);

        await Assert.That(File.Exists(leftover)).IsFalse();
        await Assert.That(File.Exists(config)).IsFalse();
    }

    [Test]
    public async Task A_sweep_with_nothing_left_over_is_a_no_op() {
        ContextBridgeFiles.DeleteLeftovers(Tmp.Path);
        ContextServerConfigFiles.DeleteLeftovers(Tmp.Path);

        await Assert.That(Directory.Exists(Path.Combine(Tmp.Path, "context-bridge"))).IsFalse();
    }
}
