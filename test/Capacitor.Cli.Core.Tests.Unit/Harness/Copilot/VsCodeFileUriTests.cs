using Capacitor.Cli.Core.Harness.Copilot;

namespace Capacitor.Cli.Core.Tests.Unit.Harness.Copilot;

public class VsCodeFileUriTests {
    /// <summary>VS Code writes a Windows folder with its drive colon escaped; it reads as the same path as the unescaped
    /// form, on every OS.</summary>
    [Test]
    [Arguments("file:///c%3A/work/copilot-demo")]
    [Arguments("file:///c%3a/work/copilot-demo")]
    public async Task An_escaped_drive_colon_reads_as_the_drive(string uri) =>
        await Assert.That(VsCodeFileUri.LocalPath(uri)).IsEqualTo(new Uri("file:///c:/work/copilot-demo").LocalPath);

    [Test]
    public async Task A_folder_as_vs_code_writes_it_reads_as_the_folder() {
        using var tmp = new TempDir();
        var folder = tmp.CreateDir("a b").Path;

        await Assert.That(VsCodeFileUri.LocalPath(VsCodeFolderUri.For(folder))).IsEqualTo(folder);
    }

    [Test]
    [Arguments("vscode-vfs://github/acme/repo")]
    [Arguments("not a uri")]
    [Arguments(null)]
    public async Task Anything_but_a_file_uri_has_no_path(string? uri) =>
        await Assert.That(VsCodeFileUri.LocalPath(uri)).IsNull();
}
