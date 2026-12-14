using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// Discriminator for <see cref="AntigravityEvent.Kind"/> — agy's <c>--output-format stream-json</c>
/// NDJSON has exactly three known top-level <c>event</c> values (<c>init</c>/<c>step_update</c>/
/// <c>result</c>); anything else, including a missing <c>event</c> field, is <see cref="Unknown"/> so
/// a future/unrecognized variant is dropped rather than thrown on.
/// </summary>
internal enum AntigravityEventKind {
    Init,
    StepUpdate,
    Result,
    Unknown,
}

/// <summary>
/// Reduced, AOT-friendly DTO for one agy NDJSON line — mirrors <c>AcpSessionUpdate</c>'s role for
/// ACP updates. Flat and non-polymorphic: every field below is nullable and only ever populated for
/// the <see cref="Kind"/> it belongs to (see <see cref="AntigravityNdjson.TryParseLine"/>).
///
/// The usage counters (<see cref="InputTokens"/>/<see cref="OutputTokens"/>/
/// <see cref="ThinkingTokens"/>/<see cref="CacheReadTokens"/>/<see cref="TotalTokens"/>) are one
/// generation's, on the <c>DONE</c> <c>step_update</c> of the step it produced. <c>input_tokens</c>
/// leaves out <c>cache_read_tokens</c>, and <c>thinking_tokens</c> is part of <c>output_tokens</c>:
/// <c>total_tokens</c> is input plus output. A <c>result</c> carries the same block summed over the
/// whole conversation, every earlier turn included, so it is never counted.
///
/// The tool fields (<see cref="ToolName"/>/<see cref="ToolInputJson"/>/<see cref="ToolOutput"/>/
/// <see cref="ToolErrorType"/>/<see cref="ToolErrorMessage"/>) belong to a <c>step_update</c> whose
/// <c>step_type</c> is <c>"tool"</c> — captured live across all three states a tool step reaches:
/// <c>ACTIVE</c> (the call itself — name + parameters), <c>DONE</c> (a string <c>output</c>), and
/// <c>ERROR</c> (an object <c>error</c>). <c>ERROR</c> is an ordinary terminal state for that step,
/// not a parse failure — agy soft-denies rather than crashing.
/// </summary>
internal sealed record AntigravityEvent(
    AntigravityEventKind Kind,
    string? ConversationId  = null,
    string? Cwd             = null, // init only
    long?   StepIndex       = null, // step_update only
    string? State           = null, // step_update only, e.g. "ACTIVE" / "DONE" / "ERROR"
    string? StepType        = null, // step_update only, e.g. "agent_response" / "checkpoint" / "tool" / "unknown"
    string? TextDelta       = null, // step_update only
    string? Status          = null, // result only, e.g. "SUCCESS"
    long?   InputTokens     = null,
    long?   OutputTokens    = null,
    long?   ThinkingTokens  = null,
    long?   CacheReadTokens = null,
    long?   TotalTokens     = null,
    string? ToolName        = null, // step_type "tool" only — tool_name, falling back to tool_info.name
    string? ToolInputJson   = null, // step_type "tool" only — tool_info.parameters, verbatim JSON text
    string? ToolOutput      = null, // step_type "tool" only, state DONE — tool_info.output
    string? ToolErrorType   = null, // step_type "tool" only, state ERROR — tool_info.error.type
    string? ToolErrorMessage = null // step_type "tool" only, state ERROR — tool_info.error.message
);

/// <summary>
/// Pure translation from agy's NDJSON lines to the daemon's canonical <see cref="AcpEventEnvelope"/>
/// transcript events — no processes, no I/O, no state beyond what a caller explicitly threads
/// through <see cref="AntigravityStepAccumulator"/>. See
/// <c>docs/superpowers/specs/2026-08-06-ai1414-agy-unattended-reviewer-design.md</c>.
///
/// Neither <see cref="TryParseLine"/> nor <see cref="ToEnvelopes"/> stamps
/// <see cref="AcpEventEnvelope.Seq"/>/<see cref="AcpEventEnvelope.TimestampIso"/> — both are
/// caller/runtime-owned downstream, the same split <c>AcpEventTranslator</c> uses for the ACP path
/// (<c>AcpTranscriptForwarder</c> reassigns the real monotonic seq on send). A <see langword="null"/>
/// <c>TimestampIso</c> is harmless: the server falls back to "now".
/// </summary>
internal static class AntigravityNdjson {
    /// <summary>
    /// Parses one NDJSON line into an <see cref="AntigravityEvent"/>. Returns
    /// <see langword="null"/> for a blank line or malformed JSON — never throws. A line that parses
    /// as JSON but carries an unrecognized (or missing) <c>event</c> discriminator still returns a
    /// non-null event with <see cref="AntigravityEventKind.Unknown"/>, so a caller can tell "nothing
    /// to read" (blank/malformed) apart from "read something we don't understand yet" (schema
    /// drift) — the same distinction <c>AcpSessionUpdate</c>'s reduction makes for ACP.
    /// </summary>
    public static AntigravityEvent? TryParseLine(string line) {
        if (string.IsNullOrWhiteSpace(line)) return null;

        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(line);
        } catch (JsonException) {
            return null;
        }

        using (doc) {
            var root = doc.RootElement;
            if (!root.IsObject) return null;

            return root.Str("event") switch {
                "init"        => ParseInit(root),
                "step_update" => ParseStepUpdate(root),
                "result"      => ParseResult(root),
                _             => new AntigravityEvent(AntigravityEventKind.Unknown),
            };
        }
    }

    static AntigravityEvent ParseInit(JsonElement root) =>
        new(
            AntigravityEventKind.Init,
            ConversationId: root.Str("conversation_id"),
            Cwd: root.Obj("init")?.Str("cwd"));

    static AntigravityEvent ParseStepUpdate(JsonElement root) {
        // A malformed/schema-drifted line that named itself "step_update" but has no such object is
        // treated as Unknown rather than a step_update with every field null — the caller (the step
        // accumulator) requires a StepIndex to do anything, and a real one is never absent.
        if (root.Obj("step_update") is not { } su) return new AntigravityEvent(AntigravityEventKind.Unknown);

        var usage    = su.Obj("usage");
        var toolInfo = su.Obj("tool_info");
        var toolErr  = toolInfo?.Obj("error");

        return new AntigravityEvent(
            AntigravityEventKind.StepUpdate,
            ConversationId: su.Str("conversation_id"),
            StepIndex: su.Num("step_index"),
            State: su.Str("state"),
            StepType: su.Str("step_type"),
            TextDelta: su.Str("text_delta"),
            InputTokens: usage?.Num("input_tokens"),
            OutputTokens: usage?.Num("output_tokens"),
            ThinkingTokens: usage?.Num("thinking_tokens"),
            CacheReadTokens: usage?.Num("cache_read_tokens"),
            TotalTokens: usage?.Num("total_tokens"),
            // tool_name is the top-level field agy actually sends; tool_info.name is the fallback
            // seen alongside it — never observed to differ, but the top-level field is preferred.
            ToolName: su.Str("tool_name") ?? toolInfo?.Str("name"),
            ToolInputJson: toolInfo?.Obj("parameters")?.GetRawText(),
            ToolOutput: toolInfo?.Str("output"),
            ToolErrorType: toolErr?.Str("type"),
            ToolErrorMessage: toolErr?.Str("message"));
    }

    static AntigravityEvent ParseResult(JsonElement root) {
        if (root.Obj("result") is not { } result) return new AntigravityEvent(AntigravityEventKind.Unknown);

        var usage = result.Obj("usage");
        return new AntigravityEvent(
            AntigravityEventKind.Result,
            ConversationId: result.Str("conversation_id"),
            Status: result.Str("status"),
            InputTokens: usage?.Num("input_tokens"),
            OutputTokens: usage?.Num("output_tokens"),
            ThinkingTokens: usage?.Num("thinking_tokens"),
            CacheReadTokens: usage?.Num("cache_read_tokens"),
            TotalTokens: usage?.Num("total_tokens"));
    }

    /// <summary>
    /// Translates ONE <paramref name="evt"/> directly into envelopes — only
    /// <see cref="AntigravityEventKind.Init"/> yields anything here.
    /// <see cref="AntigravityEventKind.Result"/> NEVER yields a <c>session_ended</c> envelope: the
    /// server's <c>EndAgentSession</c> owns termination, and the runtime instead reads
    /// <see cref="AntigravityEvent.Status"/> off this same event to drive its own logical-terminal
    /// state (a translation concern, not this pure mapper's). <see cref="AntigravityEventKind.StepUpdate"/>
    /// always yields <c>[]</c> here — a single step_update line is never enough on its own; text,
    /// tool calls/results, and usage all aggregate per step and only become envelopes through
    /// <see cref="AntigravityStepAccumulator.Flush"/>. <see cref="AntigravityEventKind.Unknown"/>
    /// yields <c>[]</c>.
    /// </summary>
    public static IReadOnlyList<AcpEventEnvelope> ToEnvelopes(AntigravityEvent evt, string? model) =>
        evt.Kind switch {
            AntigravityEventKind.Init =>
                [new AcpEventEnvelope(
                    Kind: AcpEventKind.SessionStarted,
                    Cwd: evt.Cwd,
                    Model: model,
                    RawSessionId: evt.ConversationId)],

            _ => [],
        };
}

/// <summary>
/// Per-step accumulator for agy's <c>text_delta</c> stream, per-step usage counters, and a tool
/// step's call/result lifecycle — the small piece of state <see cref="AntigravityNdjson"/> itself
/// deliberately stays free of. One instance tracks however many step indices the caller feeds it
/// concurrently; a step's buffer is dropped once it reaches a terminal state, so a caller that never
/// revisits a step index leaks nothing.
///
/// Deltas accumulate regardless of <c>state</c> — a real fixture shows the tail of a text stream
/// arriving on the SAME event that flips a step to <c>DONE</c>, so a delta must never be dropped
/// just because its event happens to be the terminal one for that step. Text/usage envelopes only
/// ever flush for a step whose LATEST <see cref="AntigravityEvent.State"/> is terminal
/// (<c>DONE</c> or <c>ERROR</c> — both are ordinary terminal states for a step, not protocol
/// violations) — never a fabricated envelope, never a still-<c>ACTIVE</c> step's text.
///
/// A <c>step_type: "tool"</c> step is the one case with a THIRD envelope shape and an emission
/// point earlier than terminal: its <c>ACTIVE</c> state carries the call itself (name + parameters),
/// which flushes as a <c>tool_call</c> as soon as it's seen — not deferred to terminal, since a long
/// running tool's call is meaningful transcript content on its own. Its terminal state
/// (<c>DONE</c> with a string <c>output</c>, or <c>ERROR</c> with an object <c>error</c>) then
/// flushes a <c>tool_result</c>. If a step is only ever observed at its terminal state (no prior
/// <c>ACTIVE</c> reached this accumulator, e.g. a reconnect mid-turn), both envelopes flush together
/// on that one <see cref="Flush"/> call, call before result.
/// </summary>
/// <param name="toolResultText">The text a finished step returned to the model, by step index, from agy's own
/// conversation store; null when the store has none for it.</param>
internal sealed class AntigravityStepAccumulator(Func<long, string?>? toolResultText = null) {
    /// <summary>The result of a call the user interrupted: the server reads this marker as an interrupt, not a failure.</summary>
    internal const string InterruptedResult = "[Request interrupted by user for tool use]";

    sealed class StepBuffer {
        public readonly StringBuilder Text = new();
        public string?  StepType;
        public string?  State;
        public bool     HasUsage;
        public long     InputTokens;
        public long     CacheReadTokens;
        public long     OutputTokens;
        public long     ThinkingTokens;
        public bool     IsTool;
        public bool     ToolCallEmitted;
        public string?  ToolName;
        public string?  ToolInputJson;
        public string?  ToolOutput;
        public string?  ToolErrorType;
        public string?  ToolErrorMessage;
    }

    readonly record struct Generation(long Input, long CacheRead, long Output, long Thinking);

    readonly Dictionary<long, StepBuffer> _steps = new();

    readonly List<Generation> _unpriced = [];

    /// <summary>Whether a generation's tokens wait for <see cref="PriceHeld"/>.</summary>
    public bool HoldsTokens => _unpriced.Count > 0;

    /// <summary>
    /// Folds one <see cref="AntigravityEventKind.StepUpdate"/> event into its step's buffer.
    /// Anything else — including a null <see cref="AntigravityEvent.StepIndex"/>, which a
    /// malformed/partial line can produce — is silently ignored: this accumulator only ever holds
    /// step_update state.
    /// </summary>
    public void Add(AntigravityEvent evt) {
        if (evt.Kind != AntigravityEventKind.StepUpdate || evt.StepIndex is not { } index) return;

        if (!_steps.TryGetValue(index, out var buf)) _steps[index] = buf = new StepBuffer();

        if (evt.StepType is { Length: > 0 }) buf.StepType = evt.StepType;
        buf.State = evt.State;
        if (evt.TextDelta is { Length: > 0 } delta) buf.Text.Append(delta);

        if (evt.InputTokens is not null || evt.OutputTokens is not null || evt.ThinkingTokens is not null
                || evt.CacheReadTokens is not null || evt.TotalTokens is not null) {
            buf.HasUsage        = true;
            buf.InputTokens     = evt.InputTokens ?? 0;
            buf.CacheReadTokens = evt.CacheReadTokens ?? 0;
            buf.OutputTokens    = evt.OutputTokens ?? 0;
            buf.ThinkingTokens  = evt.ThinkingTokens ?? 0;
        }

        if (buf.StepType == "tool") {
            buf.IsTool = true;
            if (evt.ToolName is not null) buf.ToolName = evt.ToolName;
            if (evt.ToolInputJson is not null) buf.ToolInputJson = evt.ToolInputJson;
            if (evt.ToolOutput is not null) buf.ToolOutput = evt.ToolOutput;
            if (evt.ToolErrorType is not null) buf.ToolErrorType = evt.ToolErrorType;
            if (evt.ToolErrorMessage is not null) buf.ToolErrorMessage = evt.ToolErrorMessage;
        }
    }

    /// <summary>
    /// Emits whatever is ready across every tracked step, in ascending step-index order, dropping a
    /// step's buffer once it reaches terminal (<c>DONE</c> or <c>ERROR</c>).
    ///
    /// A <c>tool</c> step contributes a <c>tool_call</c> the first time it has a name (regardless of
    /// state — this is the one non-terminal emission), under the name and input
    /// <see cref="AntigravityToolNames"/> translates it to, and, once terminal, always a
    /// <c>tool_result</c>: the error's <c>message</c> (prefixed with its <c>type</c>), or the output
    /// without its timestamp header, empty when there was none. It is an error for an <c>ERROR</c>
    /// step and for a command that exited non-zero or failed to run. Any other step contributes, only
    /// once terminal, an <c>assistant_text</c> when it accumulated any text and its
    /// <see cref="AntigravityUsage"/> when its terminal event carried a usage block — a content-free
    /// terminal step (e.g. a bare <c>user_input</c> marker) yields neither. A step still <c>ACTIVE</c>
    /// (and not a tool call) is left untouched for a later <see cref="Flush"/> call.
    /// <para>Without a <paramref name="model"/> a generation's context occupancy is emitted and its tokens are held
    /// for <see cref="PriceHeld"/>, each generation once.</para>
    /// </summary>
    public IReadOnlyList<AcpEventEnvelope> Flush(string? model) {
        List<AcpEventEnvelope>? envelopes = null;
        List<long>?             done      = null;

        foreach (var index in _steps.Keys.OrderBy(k => k)) {
            var buf      = _steps[index];
            var terminal = buf.State is "DONE" or "ERROR";

            if (buf is { IsTool: true, ToolCallEmitted: false, ToolName: { } nativeName }) {
                var (name, input) = AntigravityToolNames.Translate(nativeName, buf.ToolInputJson);
                (envelopes ??= []).Add(new AcpEventEnvelope(
                    Kind: AcpEventKind.ToolCall,
                    ToolCallId: index.ToString(),
                    ToolName: name,
                    ToolInputJson: input));
                buf.ToolCallEmitted = true;
            }

            if (!terminal) continue; // still ACTIVE — the call (if any) is out, nothing else is ready yet

            (done ??= []).Add(index);

            if (buf.IsTool) (envelopes ??= []).Add(ToolResult(index, buf));

            if (buf.Text.Length > 0) {
                (envelopes ??= []).Add(new AcpEventEnvelope(
                    Kind: AcpEventKind.AssistantText,
                    Text: buf.Text.ToString()));
            }

            if (buf.HasUsage) {
                (envelopes ??= []).Add(AntigravityUsage.Context(model, buf.InputTokens, buf.CacheReadTokens));

                if (AntigravityUsage.Tokens(model, buf.InputTokens, buf.CacheReadTokens, buf.OutputTokens, buf.ThinkingTokens) is { } tokens)
                    envelopes.Add(tokens);
                else
                    _unpriced.Add(new Generation(buf.InputTokens, buf.CacheReadTokens, buf.OutputTokens, buf.ThinkingTokens));
            }
        }

        if (done is not null) foreach (var index in done) _steps.Remove(index);

        return envelopes ?? [];
    }

    /// <summary>The held generations' tokens under <paramref name="model"/>, in the order they ran. Each is released
    /// once, and without a model they are dropped: the server would count none of them.</summary>
    public IReadOnlyList<AcpEventEnvelope> PriceHeld(string? model) {
        var priced = _unpriced.Select(g => AntigravityUsage.Tokens(model, g.Input, g.CacheRead, g.Output, g.Thinking))
                              .OfType<AcpEventEnvelope>()
                              .ToList();
        _unpriced.Clear();

        return priced;
    }

    /// <summary>Settles every call still running as interrupted, for a turn whose process was killed under it.</summary>
    public IReadOnlyList<AcpEventEnvelope> SettleOpenCalls() {
        var open = _steps.Where(s => s.Value is { IsTool: true, ToolCallEmitted: true } && s.Value.State is not ("DONE" or "ERROR"))
                         .Select(s => s.Key)
                         .OrderBy(k => k)
                         .ToList();

        foreach (var index in open) _steps.Remove(index);

        return [.. open.Select(index => new AcpEventEnvelope(
            Kind: AcpEventKind.ToolResult,
            ToolCallId: index.ToString(),
            ToolResult: InterruptedResult,
            ToolIsError: true))];
    }

    // Every terminal tool step settles its call, even one that reported no output: an unsettled call
    // reads as still running for the rest of the session.
    AcpEventEnvelope ToolResult(long index, StepBuffer buf) {
        string text;
        bool   isError;
        if (buf.ToolErrorMessage is { } message) {
            text    = buf.ToolErrorType is { Length: > 0 } type ? $"{type}: {message}" : message;
            isError = true;
        } else {
            text    = WithoutTimestampHeader(StoredResultText(index, buf) ?? buf.ToolOutput ?? "");
            isError = buf.State == "ERROR" || (buf.ToolName == "run_command" && CommandFailed(text));
        }

        return new AcpEventEnvelope(
            Kind: AcpEventKind.ToolResult,
            ToolCallId: index.ToString(),
            ToolResult: text,
            ToolIsError: isError);
    }

    // A read streams only the size of what it read and a web search streams nothing; the text the model got is in
    // agy's own store.
    string? StoredResultText(long index, StepBuffer buf) =>
        buf is { ToolName: "read_file" or "search_web", State: "DONE" } ? toolResultText?.Invoke(index) : null;

    // agy opens a command's output with "Created At:" / "Completed At:" lines, sometimes twice over.
    static string WithoutTimestampHeader(string output) {
        var rest = output.AsSpan();
        while (rest.StartsWith("Created At:") || rest.StartsWith("Completed At:")) {
            var newline = rest.IndexOf('\n');
            rest = newline < 0 ? [] : rest[(newline + 1)..];
        }
        return rest.Length == output.Length ? output : rest.ToString();
    }

    // The status line leads the body, so a command whose own output prints the same words does not count.
    static bool CommandFailed(string text) {
        if (text.StartsWith("Command failed to run:", StringComparison.Ordinal)) return true;
        const string exited = "Command exited with code ";
        if (!text.StartsWith(exited, StringComparison.Ordinal)) return false;
        var code = text.AsSpan(exited.Length);
        var end  = code.IndexOf('.');
        return end > 0 && int.TryParse(code[..end], out var exitCode) && exitCode != 0;
    }
}
