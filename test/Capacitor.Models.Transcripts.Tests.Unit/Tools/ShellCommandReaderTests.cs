using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tests.Unit.Tools;

public class ShellCommandReaderTests {
    [Test]
    [Arguments("cat a.cs", "read a.cs")]
    [Arguments("  cat -n a.cs b.cs", "read a.cs; read b.cs")]
    [Arguments("cat a.cs -n", "read a.cs")]
    [Arguments("/bin/cat 'my file.cs'", "read my file.cs")]
    [Arguments("cat -- -odd", "read -odd")]
    [Arguments("cat \"a b.cs\" c\\ d.cs", "read a b.cs; read c d.cs")]
    [Arguments("cat a.cs 2>/dev/null", "read a.cs")]
    [Arguments("cat a.cs 2>&1 | head -20", "read a.cs")]
    [Arguments("head a.cs", "read a.cs")]
    [Arguments("head -n 40 a.cs", "read a.cs +40")]
    [Arguments("head -40 a.cs", "read a.cs +40")]
    [Arguments("head -c 100 a.cs", "read a.cs")]
    [Arguments("tail -n 5 a.cs", "read a.cs")]
    [Arguments("tail -n +5 a.cs", "read a.cs @5")]
    [Arguments("sed -n '10,19p' a.cs", "read a.cs @10+10")]
    [Arguments("sed -n 10p a.cs", "read a.cs @10+1")]
    [Arguments("sed -n '10,$p' a.cs", "read a.cs @10")]
    [Arguments("cat a.cs | sed -n '1,5p'", "read a.cs")]
    [Arguments("rg foo", "search foo")]
    [Arguments("rg -n 'foo bar' src test", "search foo bar in src; search foo bar in test")]
    [Arguments("rg -n -g '*.cs' foo src", "search foo in src for *.cs")]
    [Arguments("rg -e -foo src", "search -foo in src")]
    [Arguments("rg 'a|b$' src", "search a|b$ in src")]
    [Arguments("rg \"end$\" src", "search end$ in src")]
    [Arguments("rg --files", "list")]
    [Arguments("rg --files src -g '*.cs'", "list src for *.cs")]
    [Arguments("rg foo src | head -50", "search foo in src")]
    [Arguments("grep -rn foo src", "search foo in src")]
    [Arguments("grep -rn foo", "search foo")]
    [Arguments("grep foo a.cs", "search foo in a.cs")]
    [Arguments("grep -r --include='*.cs' foo .", "search foo in . for *.cs")]
    [Arguments("cat a.cs | grep -n foo", "read a.cs; search foo")]
    [Arguments("ls", "list")]
    [Arguments("ls -la src test", "list src; list test")]
    [Arguments("ls --color=always src", "list src")]
    [Arguments("ls --color src", "list src")]
    [Arguments("grep -r --color=auto foo src", "search foo in src")]
    [Arguments("cat a.cs | tee copy", "read a.cs; write copy")]
    [Arguments("cat a.cs\ncat b.cs\n", "read a.cs; read b.cs")]
    [Arguments("cat a.cs\n\nrg foo src", "read a.cs; search foo in src")]
    [Arguments("bash -lc 'cat a.cs'", "read a.cs")]
    [Arguments("/bin/zsh -lc \"rg foo src | head -5\"", "search foo in src")]
    [Arguments("rtk cat a.cs", "read a.cs")]
    [Arguments("rtk rg foo src", "search foo in src")]
    [Arguments("rtk sed -n '1,20p' a.cs", "read a.cs @1+20")]
    [Arguments("rtk proxy head -n 3 a.cs", "read a.cs +3")]
    [Arguments("curl https://example.org/docs", "fetch https://example.org/docs")]
    [Arguments("curl -sSL -H 'Accept: text/html' \"https://example.org/?a=1&b=2\" | head -20", "fetch https://example.org/?a=1&b=2")]
    [Arguments("curl -X GET http://example.org", "fetch http://example.org")]
    public async Task Understands(string command, string expected) =>
        await Assert.That(Describe(ShellCommandReader.Read(command))).IsEqualTo(expected);

    /// Each of these can write, run something else, or mean something its words alone do not say.
    [Test]
    // Writes, in place and through a redirect.
    [Arguments("sed -i 's/a/b/' a.cs")]
    [Arguments("sed -n 's/a/b/w out' a.cs")]
    [Arguments("sed -n '1,5p;w out' a.cs")]
    [Arguments("sed -n '1e rm -rf x' a.cs")]
    [Arguments("sed -n -i '1,5p' a.cs")]
    [Arguments("sed -n 1p '-ew out'")]
    [Arguments("sed -n 1p -i")]
    [Arguments("cat a.cs > b.cs")]
    [Arguments("cat a.cs >> b.cs")]
    [Arguments("cat a.cs 2> errors")]
    [Arguments("cat a.cs 2>/dev/nullx")]
    [Arguments("cat a.cs '2'>/dev/null")]
    [Arguments("cat a.cs >| b.cs")]
    [Arguments("cat a.cs &> b.cs")]
    [Arguments("cat a.cs | tee -a b.cs")]
    [Arguments("cat a.cs | tee /dev/stderr")]
    [Arguments("cat a.cs\ncat b.cs | tee c.cs")]
    [Arguments("cat a.cs | dd of=b.cs")]
    [Arguments("cat a.cs | xargs rm")]
    // Conditional, background and grouped.
    [Arguments("cat a.cs && rm a.cs")]
    [Arguments("cat a.cs || rm a.cs")]
    [Arguments("cat a.cs; rm a.cs")]
    [Arguments("cat a.cs & rm a.cs")]
    [Arguments("cat a.cs |& tee b.cs")]
    [Arguments("cat a.cs\nrm a.cs")]
    [Arguments("rm a.cs\ncat a.cs")]
    [Arguments("(cat a.cs)")]
    [Arguments("{ cat a.cs; }")]
    [Arguments("if true\nthen cat a.cs\nfi")]
    [Arguments("! cat a.cs")]
    [Arguments("cat a.cs |")]
    [Arguments("| cat a.cs")]
    // Words the shell makes up.
    [Arguments("cat $(rm a.cs)")]
    [Arguments("cat `rm a.cs`")]
    [Arguments("cat \"$(rm a.cs)\"")]
    [Arguments("cat \"`rm a.cs`\"")]
    [Arguments("cat $FILE")]
    [Arguments("cat \"$FILE\"")]
    [Arguments("cat $'a\\nb'")]
    [Arguments("cat <(rm a.cs)")]
    [Arguments("cat < a.cs")]
    [Arguments("cat <<EOF\nrm\nEOF")]
    [Arguments("cat <<< text")]
    [Arguments("cat *.cs")]
    [Arguments("cat a?.cs")]
    [Arguments("cat [ab].cs")]
    [Arguments("cat {a,b}.cs")]
    [Arguments("cat ~/a.cs")]
    [Arguments("cat =ls")]
    [Arguments("cat a.cs # rm")]
    [Arguments("X=1 cat a.cs")]
    [Arguments("cat 'a.cs")]
    [Arguments("cat \"a.cs")]
    [Arguments("cat a.cs\\")]
    [Arguments("cat a.cs\r\nrm b.cs")]
    // Options that run something, read a pattern from elsewhere, or are unknown.
    [Arguments("rg --pre ./script foo")]
    [Arguments("rg --pre=./script foo")]
    [Arguments("rg foo src --pre ./script")]
    [Arguments("rg -f patterns src")]
    [Arguments("rg -z foo src")]
    [Arguments("rg -e foo -e bar src")]
    [Arguments("rg --hostname-bin ./script foo")]
    [Arguments("rg --no-such-flag foo")]
    [Arguments("grep -f patterns a.cs")]
    [Arguments("grep foo")]
    [Arguments("grep foo -")]
    [Arguments("cat")]
    [Arguments("cat -")]
    [Arguments("cat a.cs --output=b.cs")]
    [Arguments("cat --number=always a.cs")]
    [Arguments("rg --hidden= foo src")]
    [Arguments("cat ''")]
    [Arguments("tail -f a.cs")]
    [Arguments("head -n -5 a.cs")]
    [Arguments("ls --no-such-flag")]
    [Arguments("ls | grep foo")]
    // Another program behind a known name, and wrappers that are more than a wrapper.
    [Arguments("./cat a.cs")]
    [Arguments("/tmp/bin/cat a.cs")]
    [Arguments("/usr/bin/../../tmp/cat a.cs")]
    [Arguments("sudo cat a.cs")]
    [Arguments("env cat a.cs")]
    [Arguments("command cat a.cs")]
    [Arguments("bash -lc 'cat a.cs' extra")]
    [Arguments("bash -lc 'cat a.cs' | tee b.cs")]
    [Arguments("bash -ic 'cat a.cs'")]
    [Arguments("bash -lc 'cat a.cs && rm a.cs'")]
    [Arguments("bash script.sh")]
    [Arguments("bash -c \"bash -c \\\"bash -c 'cat a.cs'\\\"\"")]
    [Arguments("rtk git status")]
    [Arguments("rtk read a.cs")]
    [Arguments("rtk proxy rm a.cs")]
    [Arguments("rtk")]
    [Arguments("python3 -c 'print(open(\"a.cs\").read())'")]
    [Arguments("find . -name '*.cs' -delete")]
    [Arguments("echo cat a.cs")]
    // A fetch that sends, saves or asks for more than one thing.
    [Arguments("curl -o out https://example.org")]
    [Arguments("curl -O https://example.org/a")]
    [Arguments("curl -d a=b https://example.org")]
    [Arguments("curl -F a=@b https://example.org")]
    [Arguments("curl -T a.cs https://example.org")]
    [Arguments("curl -X POST https://example.org")]
    [Arguments("curl --request DELETE https://example.org")]
    [Arguments("curl -K config https://example.org")]
    [Arguments("curl -H @headers https://example.org")]
    [Arguments("curl -I https://example.org")]
    [Arguments("curl https://example.org https://example.com")]
    [Arguments("curl 'https://example.org/[1-9]'")]
    [Arguments("curl https://user:secret@example.org")]
    [Arguments("curl file:///etc/passwd")]
    [Arguments("curl example.org")]
    [Arguments("curl -c jar https://example.org")]
    [Arguments("curl -D headers https://example.org")]
    [Arguments("wget https://example.org")]
    [Arguments("")]
    [Arguments("   \n ")]
    public async Task Leaves_whole_what_it_cannot_prove(string command) =>
        await Assert.That(Describe(ShellCommandReader.Read(command))).IsNull();

    [Test]
    public async Task Reads_an_argument_vector_word_for_word() {
        await Assert.That(Describe(ShellCommandReader.Read(["cat", "a b.cs", "$FILE", "*.cs"]))).IsEqualTo("read a b.cs; read $FILE; read *.cs");
        await Assert.That(Describe(ShellCommandReader.Read(["cat", "a.cs", "|", "tee", "b.cs"]))).IsEqualTo("read a.cs; read |; read tee; read b.cs");
        await Assert.That(Describe(ShellCommandReader.Read(["bash", "-lc", "cat a.cs | tee b.cs"]))).IsEqualTo("read a.cs; write b.cs");
        await Assert.That(ShellCommandReader.Read(Array.Empty<string>())).IsNull();
        await Assert.That(ShellCommandReader.Read(["cat a.cs"])).IsNull();
    }

    [Test]
    public async Task Gives_up_on_a_script_too_long_to_be_a_plain_command() =>
        await Assert.That(ShellCommandReader.Read("cat " + new string('a', 20_000))).IsNull();

    static string? Describe(IReadOnlyList<ToolOperation>? operations) => operations is null ? null : string.Join("; ", operations.Select(Describe));

    static string Describe(ToolOperation operation) => operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead => $"read {operation.FileRead.Path}{Range(operation.FileRead)}",
        ToolOperation.TargetOneofCase.FileSearch => $"search {operation.FileSearch.Query}{(operation.FileSearch.HasPath ? " in " + operation.FileSearch.Path : "")}{(operation.FileSearch.HasPattern ? " for " + operation.FileSearch.Pattern : "")}",
        ToolOperation.TargetOneofCase.FileList => $"list{(operation.FileList.HasPath ? " " + operation.FileList.Path : "")}{(operation.FileList.HasPattern ? " for " + operation.FileList.Pattern : "")}",
        ToolOperation.TargetOneofCase.FileChange  => $"{operation.FileChange.Op} {operation.FileChange.Path}",
        ToolOperation.TargetOneofCase.WebFetchUrl => $"fetch {operation.WebFetchUrl}",
        _                                         => operation.ToString(),
    };

    static string Range(ToolFileRead read) {
        var first = read.HasFirstLine ? $"@{read.FirstLine}" : "";
        var limit = read.HasLimit ? $"+{read.Limit}" : "";
        return first + limit is { Length: > 0 } range ? " " + range : "";
    }
}
