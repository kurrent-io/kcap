using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Tests.Unit.Tools;

public class PatchEnvelopeTests {
    [Test]
    public async Task Each_file_of_a_patch_is_a_change_in_its_order() {
        var changes = PatchEnvelope.Read("""
            *** Begin Patch
            *** Add File: new.cs
            +*** Delete File: text.cs
            *** Update File: a.cs
            @@
            -old
            +new
            *** Update File: b.cs
            *** Move to: c.cs
            *** Delete File: d.cs
            *** End Patch
            """)!;

        await Assert.That(string.Join(", ", changes.Select(c => $"{c.ToolKind} {c.FileChange.Op} {c.FileChange.Path}{(c.FileChange.HasTo ? ">" + c.FileChange.To : "")}")))
            .IsEqualTo("edit create new.cs, edit edit a.cs, move move b.cs>c.cs, delete delete d.cs");
    }

    [Test]
    [Arguments("--- a.cs\n+++ a.cs\n")]
    [Arguments("*** Begin Patch\n*** End Patch")]
    [Arguments("")]
    public async Task Text_that_is_no_such_patch_names_no_files(string text) => await Assert.That(PatchEnvelope.Read(text) ?? []).IsEmpty();
}
