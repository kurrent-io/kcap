namespace Capacitor.Cli.Core.Tests.Unit;

public class StorageCheckTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    public async Task A_folder_that_takes_a_write_is_left_as_it_was() {
        var folder = Tmp.CreateDir("data");

        await Assert.That(StorageCheck.Run([folder])).IsNull();
        await Assert.That(Directory.EnumerateFileSystemEntries(folder)).IsEmpty();
    }

    /// <summary>Checking a machine kcap never ran on must not create its folders.</summary>
    [Test]
    public async Task A_folder_that_is_not_there_is_no_problem_and_is_not_created() {
        var folder = Tmp.PathTo("none");

        await Assert.That(StorageCheck.Run([folder])).IsNull();
        await Assert.That(Directory.Exists(folder)).IsFalse();
    }

    [Test, ExcludeOn(TUnit.Core.Enums.OS.Windows)] // Unix permissions
    public async Task The_folder_that_refuses_a_write_is_named() {
        var open   = Tmp.CreateDir("open");
        var closed = Tmp.CreateDir("closed");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        await Assert.That(StorageCheck.Run([open, closed])).IsEqualTo(new StorageProblem(StorageProblemKinds.Denied, closed));
    }

    /// <summary>A file standing where the folder should be fails the write without saying why.</summary>
    [Test]
    public async Task A_failure_that_does_not_tell_leaves_the_last_answer_standing() {
        var last = new StorageProblem(StorageProblemKinds.Full, "/data");
        var file = Tmp.CreateFile("not-a-folder");

        await Assert.That(StorageCheck.Run([file], last)).IsEqualTo(last);
        await Assert.That(StorageCheck.Run([file])).IsNull();
        await Assert.That(StorageCheck.Run([Tmp.CreateDir("data")], last)).IsNull();
    }

    /// <summary>The number each system gives for no space left and for a read-only disk. Anything else says nothing the
    /// user could act on.</summary>
    [Test]
    public async Task A_full_disk_is_told_from_a_read_only_one_and_from_other_failures() {
        var (full, readOnly, tooManyOpenFiles) = OperatingSystem.IsWindows()
            ? (unchecked((int)0x80070070), unchecked((int)0x80070013), unchecked((int)0x80070004))
            : (28, 30, 24);

        await Assert.That(StorageCheck.KindOf(new IOException("", full))).IsEqualTo(StorageProblemKinds.Full);
        await Assert.That(StorageCheck.KindOf(new IOException("", readOnly))).IsEqualTo(StorageProblemKinds.Denied);
        await Assert.That(StorageCheck.KindOf(new IOException("", tooManyOpenFiles))).IsNull();
    }
}
