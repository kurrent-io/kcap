using System.Globalization;
using System.Text;

namespace Capacitor.Tests.Helpers;

/// <summary>Writes a Codex transcript of any size, the same one every time. A turn carries a prompt, encrypted reasoning,
/// a shell call with its end record and output, an answer, a running token total and the turn's end; every tenth also
/// searches the web, whose record carries no id and takes the one reported just before it.</summary>
/// <param name="outputLength">Characters in each shell call's output.</param>
public sealed class CodexRollout(int outputLength = 4096) {
    static readonly DateTimeOffset Start = new(2026, 9, 4, 9, 0, 0, TimeSpan.Zero);

    readonly string _output = string.Concat(Enumerable.Range(0, outputLength / 16 + 1).Select(i => $"src/file{i % 97:D3}.cs:{i:D5}: match\\n"))[..outputLength].TrimEnd('\\');

    long _records;

    public int Turns { get; private set; }

    /// <summary>The id a search's end record reports, for the record after it to take.</summary>
    public static string SearchEnd(string callId) =>
        $$$"""{"timestamp":"2026-09-30T09:00:00.000Z","type":"event_msg","payload":{"type":"web_search_end","call_id":"{{{callId}}}","query":"resume"}}""";

    public static string SearchCall =>
        """{"timestamp":"2026-09-30T09:00:01.000Z","type":"response_item","payload":{"type":"web_search_call","status":"completed","action":{"type":"search","query":"resume"}}}""";

    /// <summary>Appends whole turns until the file is at least <paramref name="bytes"/> long.</summary>
    public void Grow(string path, long bytes) {
        using var file   = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 1 << 16);

        for (var length = file.Length; length < bytes;) {
            foreach (var line in NextTurn()) {
                writer.Write(line);
                writer.Write('\n');
                length += line.Length + 1;
            }
        }
    }

    public IEnumerable<string> NextTurn() {
        var turn = Turns++;

        yield return Record("turn_context", $$"""{"turn_id":"t{{turn}}","cwd":"/repo","model":"gpt-5.5-codex"}""");
        yield return Item($$"""{"type":"message","role":"user","content":[{"type":"input_text","text":"Look at part {{turn}} of the build."}]}""");
        yield return Item($$"""{"type":"reasoning","summary":[],"encrypted_content":"gAAAA-{{turn}}"}""");
        yield return Item($$$"""{"type":"function_call","name":"exec_command","call_id":"call_{{{turn}}}","arguments":"{\"cmd\":\"rg match src/{{{turn}}}\"}"}""");
        yield return Event($$"""{"type":"exec_command_end","call_id":"call_{{turn}}","duration":{"secs":0,"nanos":120000000},"exit_code":0}""");
        yield return Item($$"""{"type":"function_call_output","call_id":"call_{{turn}}","output":"{{turn}}: {{_output}}"}""");

        if (turn % 10 == 0) {
            yield return Event($$"""{"type":"web_search_end","call_id":"search_{{turn}}","query":"part {{turn}}"}""");
            yield return Item($$$"""{"type":"web_search_call","status":"completed","action":{"type":"search","query":"part {{{turn}}}"}}""");
        }

        yield return Item($$"""{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Part {{turn}} is fine."}]}""");
        yield return Event($$$"""{"type":"token_count","info":{"total_token_usage":{{{Usage(turn + 1)}}},"last_token_usage":{{{Usage(1)}}},"model_context_window":258400}}""");
        yield return Event($$"""{"type":"task_complete","turn_id":"t{{turn}}","duration_ms":4200,"time_to_first_token_ms":350}""");
    }

    static string Usage(long turns) =>
        $$"""{"input_tokens":{{turns * 1200}},"cached_input_tokens":{{turns * 900}},"output_tokens":{{turns * 80}},"reasoning_output_tokens":{{turns * 20}},"total_tokens":{{turns * 1280}}}""";

    string Item(string payload) => Record("response_item", payload);

    string Event(string payload) => Record("event_msg", payload);

    string Record(string type, string payload) =>
        $$"""{"timestamp":"{{(Start + TimeSpan.FromMilliseconds(100 * _records++)).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}}","type":"{{type}}","payload":{{payload}}}""";
}
