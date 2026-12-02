using System.Text;
using Capacitor.Cli.Core.Instructions;

namespace Capacitor.Cli.Core.Tests.Unit.Instructions;

public class AgentInstructionsWriterTests {
    [Test]
    public async Task Body_carries_the_flow_offer_nudge() {
        // The steering block is how the harnesses that do NOT consult a SKILL.md as an invocable
        // skill (Copilot, Gemini, Pi, OpenCode, Antigravity) get the catalogue-flow offer
        // behavior — dropping this paragraph silently removes it on those harnesses.
        await Assert.That(KcapAgentInstructions.Body).Contains("Flows you may offer");
        await Assert.That(KcapAgentInstructions.Body).Contains("get_flow_definition");
        await Assert.That(KcapAgentInstructions.Body).DoesNotContain("proactively OFFER an independent second-harness review");
    }

    /// <summary>"Hosted" reads as a hosted service, which a local-edition user does not have: the reviewer is an
    /// agent the user's own daemon runs.</summary>
    [Test]
    public async Task Body_never_calls_the_reviewer_hosted() {
        await Assert.That(KcapAgentInstructions.Body.ToLowerInvariant()).DoesNotContain("hosted");
        await Assert.That(KcapAgentInstructions.Body).Contains("a kcap agent daemon runs");
    }

    /// <summary>Which servers are registered differs by harness and edition, so the overview names none rather than
    /// a list that reads as complete; the steering below it names the server each intent goes to.</summary>
    [Test]
    public async Task Overview_names_no_server_list() {
        var body     = KcapAgentInstructions.Body;
        var start    = body.IndexOf("This project records", StringComparison.Ordinal);
        var overview = body[start..body.IndexOf("For **why", start, StringComparison.Ordinal)];

        await Assert.That(overview).DoesNotContain("`kcap-");
    }

    /// The bytes PowerShell 5.1's `Set-Content -Encoding UTF8` writes: a BOM, the text, and its own CRLF after an
    /// LF-separated body.
    [Test]
    public async Task Write_then_remove_gives_back_the_users_file_byte_for_byte() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        byte[] seed = [0xEF, 0xBB, 0xBF, .. "# Dana's rules\n\nAlways answer in British English.\r\n"u8];
        File.WriteAllBytes(path, seed);

        await Assert.That(AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body)).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(File.ReadAllBytes(path).AsSpan().StartsWith(seed.AsSpan(0, 3))).IsTrue();

        await Assert.That(AgentInstructionsWriter.Remove(path)).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(Convert.ToHexString(File.ReadAllBytes(path))).IsEqualTo(Convert.ToHexString(seed));
    }

    [Test]
    public async Task A_new_file_has_no_bom() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("AGENTS.md");

        AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        await Assert.That(File.ReadAllBytes(path)[0]).IsEqualTo((byte)'<');
    }

    /// The bytes PowerShell 5.1's `>` writes: UTF-16 LE with a BOM. Decoded as UTF-8 the text would be NUL-interleaved,
    /// no marker would match, and the file would come back as mojibake plus a UTF-8 block.
    [Test]
    public async Task A_utf16_file_keeps_its_text_through_write_and_remove() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        const string text = "# Dana's rules\r\n\r\nAlways answer in British English.\r\n";
        File.WriteAllBytes(path, [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)]);

        await Assert.That(AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body)).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(File.ReadAllText(path)).StartsWith(text + "\n" + AgentInstructionsWriter.BeginMarker);
        await Assert.That(AgentInstructionsWriter.IsInstalled(path)).IsTrue();

        await Assert.That(AgentInstructionsWriter.Remove(path)).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(Convert.ToHexString(File.ReadAllBytes(path))).IsEqualTo(Convert.ToHexString(Encoding.UTF8.GetBytes(text)));
    }

    [Test]
    public async Task Write_creates_file_with_marked_block() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");

        var change = AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        var content = await File.ReadAllTextAsync(path);
        await Assert.That(content).Contains(AgentInstructionsWriter.BeginMarker);
        await Assert.That(content).Contains(AgentInstructionsWriter.EndMarker);
        await Assert.That(content).Contains("Prefer kcap tools");
    }

    [Test]
    public async Task IsInstalled_sees_only_a_complete_block() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("AGENTS.md");

        await Assert.That(AgentInstructionsWriter.IsInstalled(path)).IsFalse();

        tmp.CreateFile("AGENTS.md", "# Mine\n" + AgentInstructionsWriter.BeginMarker + "\nno end\n");
        await Assert.That(AgentInstructionsWriter.IsInstalled(path)).IsFalse();

        File.WriteAllText(path, "# Mine\n");
        AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);
        await Assert.That(AgentInstructionsWriter.IsInstalled(path)).IsTrue();
    }

    [Test]
    public async Task Write_is_idempotent() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");

        await Assert.That(AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body))
            .IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body))
            .IsEqualTo(AgentInstructionsWriter.Change.Unchanged);
    }

    [Test]
    public async Task Write_preserves_user_content() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        await File.WriteAllTextAsync(path, "# My rules\n\nAlways use tabs.\n");

        AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        var content = await File.ReadAllTextAsync(path);
        await Assert.That(content).Contains("Always use tabs.");
        await Assert.That(content).Contains(AgentInstructionsWriter.BeginMarker);
        await Assert.That(content.IndexOf("Always use tabs.", StringComparison.Ordinal))
            .IsLessThan(content.IndexOf(AgentInstructionsWriter.BeginMarker, StringComparison.Ordinal));
    }

    [Test]
    public async Task Write_refreshes_stale_block_in_place() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        const string staleBlock = AgentInstructionsWriter.BeginMarker + "\nOLD kcap text\n" + AgentInstructionsWriter.EndMarker;
        await File.WriteAllTextAsync(path, "# My rules\n\n" + staleBlock + "\n\nMore user notes.\n");

        var change = AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        var content = await File.ReadAllTextAsync(path);
        await Assert.That(content).DoesNotContain("OLD kcap text");
        await Assert.That(content).Contains("Prefer kcap tools");
        await Assert.That(content).Contains("# My rules");
        await Assert.That(content).Contains("More user notes.");
        await Assert.That(CountOccurrences(content, AgentInstructionsWriter.BeginMarker)).IsEqualTo(1);
    }

    [Test]
    public async Task Remove_strips_block_but_keeps_user_content() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        await File.WriteAllTextAsync(path, "# My rules\n\nAlways use tabs.\n");
        AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        var change = AgentInstructionsWriter.Remove(path);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        var content = await File.ReadAllTextAsync(path);
        await Assert.That(content).Contains("Always use tabs.");
        await Assert.That(content).DoesNotContain(AgentInstructionsWriter.BeginMarker);
        await Assert.That(content).DoesNotContain("Prefer kcap tools");
    }

    [Test]
    public async Task Remove_deletes_file_when_only_our_block() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        var change = AgentInstructionsWriter.Remove(path);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Updated);
        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task Remove_is_unchanged_when_no_block() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        await File.WriteAllTextAsync(path, "# My rules\n");

        await Assert.That(AgentInstructionsWriter.Remove(path)).IsEqualTo(AgentInstructionsWriter.Change.Unchanged);
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("# My rules\n");
    }

    [Test]
    public async Task Write_fails_closed_when_path_is_a_directory() {
        using var tmp = new TempDir();
        // Path points at an existing directory → the atomic move can't overwrite it → Failed, no throw.
        await Assert.That(AgentInstructionsWriter.Write(tmp.Path, KcapAgentInstructions.Body))
            .IsEqualTo(AgentInstructionsWriter.Change.Failed);
    }

    [Test]
    public async Task Write_fails_on_orphan_begin_marker_instead_of_duplicating() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        // BEGIN marker but no END (truncation / hand-edit / merge conflict).
        const string orphan = "# rules\n\n" + AgentInstructionsWriter.BeginMarker + "\nhalf a block, no end\n";
        await File.WriteAllTextAsync(path, orphan);

        var change = AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Failed);  // refuse, don't append a duplicate
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(orphan);      // file left untouched
    }

    [Test]
    public async Task Remove_fails_on_orphan_begin_marker() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        const string orphan = AgentInstructionsWriter.BeginMarker + "\nhalf a block, no end\n";
        await File.WriteAllTextAsync(path, orphan);

        var change = AgentInstructionsWriter.Remove(path);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Failed);  // can't safely strip a partial block
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(orphan);      // file left untouched
    }

    [Test]
    public async Task Write_fails_on_multiple_begin_markers_instead_of_corrupting() {
        using var tmp = new TempDir();
        var path = tmp.PathTo("copilot-instructions.md");
        // A prose mention of the begin marker ABOVE a real block → two BEGIN markers in the file.
        // "first BEGIN … first END" would span (and delete) the user prose in between — refuse instead.
        const string content = "# notes\n\nkcap delimits its block with " + AgentInstructionsWriter.BeginMarker + "\n\n"
                    + AgentInstructionsWriter.BeginMarker + "\nold body\n" + AgentInstructionsWriter.EndMarker + "\n";
        await File.WriteAllTextAsync(path, content);

        var change = AgentInstructionsWriter.Write(path, KcapAgentInstructions.Body);

        await Assert.That(change).IsEqualTo(AgentInstructionsWriter.Change.Failed);  // ambiguous → refuse
        await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(content);     // left untouched, no corruption
    }

    static int CountOccurrences(string haystack, string needle) {
        int count = 0, i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { count++; i += needle.Length; }
        return count;
    }
}
