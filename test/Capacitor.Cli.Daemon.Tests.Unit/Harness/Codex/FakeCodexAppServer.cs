using System.Globalization;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Daemon.Harness.Codex;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>
/// An in-process fake <c>codex app-server</c> peer: it plays the SERVER side of the JSON-RPC stdio
/// wire over duplex pipes, so <see cref="CodexAppServerHostedAgentRuntime"/>'s real
/// <c>StartAsync</c>/turn logic runs against a scriptable protocol partner with no child process.
/// Each instance answers <c>initialize</c> / <c>hooks/list</c> / <c>thread/start</c> /
/// <c>turn/start</c> / <c>turn/interrupt</c> and can inject a server→client approval request and
/// token-usage notifications. Behaviour is configured via the public fields before it is handed to a
/// spawn delegate.
/// </summary>
sealed class FakeCodexAppServer : IAsyncDisposable {
    readonly Pipe   _toServer = new(); // client -> server
    readonly Pipe   _toClient = new(); // server -> client
    Stream? _readClient;
    Stream? _writeClient;

    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _writeGate = new(1, 1);
    Task _loop = Task.CompletedTask;
    long _nextServerId = 90_000;
    readonly Dictionary<long, TaskCompletionSource<JsonElement>> _serverPending = new();
    readonly List<Task> _handlers = [];

    // ── Scripted behaviour ─────────────────────────────────────────────────────────────────────
    public string      ThreadId  = "thread-abc";
    public string      Model     = "gpt-5.3-codex";
    public JsonArray   HooksData = TrustedKcapHooks();
    public string      TurnStatus = "completed";
    public bool        InjectApprovalDuringTurn;
    public string      ApprovalMethod = "item/commandExecution/requestApproval";
    // Announced as item/started ahead of the injected approval, which then names its id.
    public JsonObject? ApprovalItem;
    public int         Fail32001TimesOnTurnStart;
    public (long input, long output, long total)? EmitUsageOnTurn;
    // Sent ahead of the thread/resume response, as the real server restates a resumed thread's cumulative usage.
    public (long input, long output, long total)? EmitUsageOnResume;
    public string?     RerouteToModelOnTurn;
    public InterruptReply OnInterrupt = InterruptReply.CompleteTurn;
    // The turns thread/resume reports, as Codex rebuilds them from the rollout.
    public JsonArray?  ResumeTurns;
    // Sent right after the thread/resume response, as the app server streams on.
    public (string Method, JsonObject Params)? NotifyAfterResume;
    // When set, turn/start is recorded at once but answered only when this completes.
    public TaskCompletionSource? HoldTurnStartResponse;
    // The next turn/start is answered with an error once released.
    public bool        FailNextTurnStart;

    // When set, turn/start responds inProgress and does NOT auto-emit turn/completed — the turn stays
    // active so a follow-up input is steered onto it. Complete it with CompleteHeldTurnAsync.
    public bool        HoldTurnOpen;
    // Records each turn's input as a completed userMessage item, as the real server does.
    public bool        EchoUserMessages;
    // Holds those items until ReleaseUserMessagesAsync, so they can arrive after later inputs were sent.
    public bool        HoldUserMessages;
    /// <summary>`model/list` pages, served in order; each page's nextCursor names the following one.</summary>
    public List<JsonArray> ModelPages = [];
    /// <summary>The `model/list` page answered with a result that is not a model list.</summary>
    public int?            MalformedModelPage;

    // ── Observed ───────────────────────────────────────────────────────────────────────────────
    public readonly List<string>       ReceivedMethods    = [];
    public readonly List<string>       InitializeOptOuts  = [];
    public string?                     LastThreadStartSandbox;
    public string?                     LastResumeSandbox;
    /// <summary>The <c>config.default_permissions</c> the last thread start or resume named.</summary>
    public string?                     LastThreadProfile;
    public bool                        LastThreadStartHadModel;
    public string?                     LastThreadStartModel;
    public bool                        LastTurnStartHadModel;
    public string?                     LastTurnStartModel;
    public string?                     LastResumeThreadId; // the threadId carried on thread/resume
    public string?                     LastTurnApprovalPolicy;
    public string?                     LastTurnSandboxType;
    public string?                     LastTurnEffort;
    public string?                     LastSteerExpectedTurnId;
    public string?                     LastSteerText;
    public string?                     LastCompactThreadId;
    public string?                     LastInterruptThreadId;
    public string?                     LastInterruptTurnId;
    int                                _compactCount;
    public JsonElement?                ApprovalResponse; // the client's response to the injected request
    int    _turnStartCount;
    string _lastTurnId = "turn-x";

    public CodexAppServerConnection ConnectClient() {
        var conn = new CodexAppServerConnection(
            writeStream: _toServer.Writer.AsStream(),
            readStream:  _toClient.Reader.AsStream(),
            logger: NullLogger<CodexAppServerConnection>.Instance);
        _readClient  = _toServer.Reader.AsStream();
        _writeClient = _toClient.Writer.AsStream();
        _loop = RunServerAsync(_cts.Token);
        return conn;
    }

    async Task RunServerAsync(CancellationToken ct) {
        using var reader = new StreamReader(_readClient!, Encoding.UTF8, false, leaveOpen: true);
        while (!ct.IsCancellationRequested) {
            string? line;
            try { line = await reader.ReadLineAsync(ct); }
            catch (OperationCanceledException) { break; }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var hasId     = root.TryGetProperty("id", out var idEl);
            var hasMethod = root.TryGetProperty("method", out var methodEl);

            if (hasId && hasMethod) {
                // Dispatch WITHOUT blocking the read loop: a handler (turn/start) may make a nested
                // server→client request whose response arrives on this very loop.
                var cloned = root.Clone();
                _handlers.Add(HandleRequestAsync(idEl.GetInt64(), methodEl.GetString() ?? "", cloned, ct));
            } else if (hasId && !hasMethod) {
                // A response to one of OUR server→client requests.
                if (_serverPending.Remove(idEl.GetInt64(), out var tcs))
                    tcs.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
            }
        }
    }

    async Task HandleRequestAsync(long id, string method, JsonElement root, CancellationToken ct) {
        ReceivedMethods.Add(method);
        var @params = root.TryGetProperty("params", out var p) ? p : default;

        switch (method) {
            case "initialize":
                if (@params.ValueKind == JsonValueKind.Object
                    && @params.TryGetProperty("capabilities", out var caps)
                    && caps.TryGetProperty("optOutNotificationMethods", out var opt)
                    && opt.ValueKind == JsonValueKind.Array)
                    foreach (var m in opt.EnumerateArray()) InitializeOptOuts.Add(m.GetString() ?? "");
                await RespondAsync(id, new JsonObject { ["userAgent"] = "codex-fake" }, ct);
                break;

            case "model/list": {
                var index = @params.ValueKind == JsonValueKind.Object && Str(@params, "cursor") is { } c ? int.Parse(c, CultureInfo.InvariantCulture) : 0;
                if (index == MalformedModelPage) {
                    await RespondAsync(id, new JsonObject { ["unexpected"] = true }, ct);
                    break;
                }

                var page  = index < ModelPages.Count ? ModelPages[index] : [];
                await RespondAsync(id, new JsonObject {
                    ["data"]       = page.DeepClone(),
                    ["nextCursor"] = index + 1 < ModelPages.Count ? (index + 1).ToString(CultureInfo.InvariantCulture) : null,
                }, ct);
                break;
            }

            case "hooks/list":
                await RespondAsync(id, new JsonObject { ["data"] = HooksData.DeepClone() }, ct);
                break;

            case "thread/start":
                if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("sandbox", out var sb))
                    LastThreadStartSandbox = sb.ValueKind == JsonValueKind.String ? sb.GetString() : null;
                LastThreadProfile = @params.Obj("config")?.Str("default_permissions");
                LastThreadStartHadModel = @params.Prop("model") is not null;
                LastThreadStartModel    = @params.Str("model");
                await RespondAsync(id, new JsonObject {
                    ["thread"]        = new JsonObject { ["id"] = ThreadId, ["sessionId"] = ThreadId, ["path"] = "/tmp/r.jsonl" },
                    ["model"]         = Model,
                    ["modelProvider"] = "openai",
                }, ct);
                break;

            case "thread/resume": {
                // Resume by thread_id: echo the requested thread id back (response.thread.id ==
                // the requested id, per the app-server schema). The daemon reads it exactly as thread/start.
                LastResumeThreadId = Str(@params, "threadId");
                LastResumeSandbox  = Str(@params, "sandbox");
                LastThreadProfile  = @params.Obj("config")?.Str("default_permissions");
                var resumedId = LastResumeThreadId ?? ThreadId;
                ThreadId = resumedId; // the resumed thread is the one its turns run on
                if (EmitUsageOnResume is { } resumed) await NotifyUsageAsync(resumedId, turnId: null, resumed, ct);
                await RespondAsync(id, new JsonObject {
                    ["thread"]        = new JsonObject {
                        ["id"] = resumedId, ["sessionId"] = resumedId, ["path"] = "/tmp/r.jsonl", ["turns"] = ResumeTurns?.DeepClone() ?? new JsonArray(),
                    },
                    ["model"]         = Model,
                    ["modelProvider"] = "openai",
                }, ct);
                if (NotifyAfterResume is var (after, afterParams)) await NotifyAsync(after, afterParams.DeepClone(), ct);
                break;
            }

            case "turn/start": {
                _turnStartCount++;
                if (_turnStartCount <= Fail32001TimesOnTurnStart) {
                    await RespondErrorAsync(id, -32001, "bounded ingress", ct);
                    break;
                }
                if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("approvalPolicy", out var ap))
                    LastTurnApprovalPolicy = ap.GetString();
                if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("sandboxPolicy", out var sp))
                    LastTurnSandboxType = sp.Str("type");
                if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("effort", out var ef))
                    LastTurnEffort = ef.GetString();
                LastTurnStartHadModel = @params.Prop("model") is not null;
                LastTurnStartModel    = @params.Str("model");

                if (HoldTurnStartResponse is { } held) await held.Task.WaitAsync(ct);
                if (FailNextTurnStart) {
                    FailNextTurnStart = false;
                    await RespondErrorAsync(id, -32603, "turn/start failed", ct);
                    break;
                }

                var turnId = "turn-" + _turnStartCount;
                _lastTurnId = turnId;
                // A held echo is stored before the ack, so a release the test sends after it cannot miss it.
                if (EchoUserMessages && HoldUserMessages) await EchoUserMessageAsync(turnId, @params, ct);
                await RespondAsync(id, new JsonObject {
                    ["turn"] = new JsonObject { ["id"] = turnId, ["status"] = "inProgress", ["items"] = new JsonArray() },
                }, ct);
                if (EchoUserMessages && !HoldUserMessages) await EchoUserMessageAsync(turnId, @params, ct);

                // Optionally inject an out-of-policy approval request mid-turn.
                if (InjectApprovalDuringTurn) {
                    var approval = new JsonObject { ["threadId"] = ThreadId, ["turnId"] = turnId };
                    if (ApprovalItem is { } item) {
                        await NotifyAsync("item/started", new JsonObject {
                            ["threadId"] = ThreadId, ["turnId"] = turnId, ["item"] = item.DeepClone(),
                        }, ct);
                        approval["itemId"] = item["id"]?.DeepClone();
                    }
                    var resp = await ServerRequestAsync(ApprovalMethod, approval, ct);
                    ApprovalResponse = resp;
                }

                if (HoldTurnOpen) break; // stay active for a follow-up turn/steer; test drives completion

                if (EmitUsageOnTurn is { } u) await NotifyUsageAsync(ThreadId, turnId, u, ct);

                if (RerouteToModelOnTurn is { } reroute)
                    await NotifyAsync("model/rerouted", new JsonObject {
                        ["threadId"] = ThreadId, ["turnId"] = turnId,
                        ["fromModel"] = Model, ["toModel"] = reroute, ["reason"] = "highRiskCyberActivity",
                    }, ct);

                await NotifyAsync("turn/completed", new JsonObject {
                    ["threadId"] = ThreadId,
                    ["turn"]     = new JsonObject { ["id"] = turnId, ["status"] = TurnStatus, ["items"] = new JsonArray() },
                }, ct);
                break;
            }

            case "turn/steer":
                LastSteerExpectedTurnId = @params.Str("expectedTurnId");
                if (@params.Arr("input") is { } steerInput && steerInput.GetArrayLength() > 0)
                    LastSteerText = steerInput[0].Str("text");
                if (EchoUserMessages && HoldUserMessages) await EchoUserMessageAsync(LastSteerExpectedTurnId ?? _lastTurnId, @params, ct);
                await RespondAsync(id, new JsonObject { ["accepted"] = true }, ct);
                if (EchoUserMessages && !HoldUserMessages) await EchoUserMessageAsync(LastSteerExpectedTurnId ?? _lastTurnId, @params, ct);
                break;

            case "thread/compact/start": {
                LastCompactThreadId = Str(@params, "threadId");
                var turnId = "compact-" + ++_compactCount;
                await RespondAsync(id, new JsonObject(), ct);
                await NotifyAsync("turn/started", new JsonObject {
                    ["threadId"] = ThreadId,
                    ["turn"]     = new JsonObject { ["id"] = turnId, ["status"] = "inProgress", ["items"] = new JsonArray() },
                }, ct);
                await NotifyAsync("item/started", new JsonObject {
                    ["threadId"] = ThreadId, ["turnId"] = turnId,
                    ["item"]     = new JsonObject { ["type"] = "contextCompaction", ["id"] = turnId + "-item" },
                }, ct);
                await NotifyAsync("turn/completed", new JsonObject {
                    ["threadId"] = ThreadId,
                    ["turn"]     = new JsonObject { ["id"] = turnId, ["status"] = "completed", ["items"] = new JsonArray() },
                }, ct);
                break;
            }

            case "turn/interrupt":
                LastInterruptThreadId = Str(@params, "threadId");
                LastInterruptTurnId   = Str(@params, "turnId");
                if (OnInterrupt == InterruptReply.Unanswered) break;
                if (OnInterrupt == InterruptReply.Error) {
                    await RespondErrorAsync(id, -32603, "interrupt failed", ct);
                    break;
                }
                await RespondAsync(id, new JsonObject(), ct);
                await NotifyAsync("turn/completed", new JsonObject {
                    ["threadId"] = ThreadId,
                    ["turn"]     = new JsonObject { ["id"] = Str(@params, "turnId") ?? "turn-x", ["status"] = "interrupted", ["items"] = new JsonArray() },
                }, ct);
                break;

            default:
                await RespondErrorAsync(id, -32601, "Method not found: " + method, ct);
                break;
        }
    }

    /// <summary>Emits <c>turn/completed</c> for the most recently started turn — the test's way to end
    /// a <see cref="HoldTurnOpen"/> turn once it has steered follow-up input onto it.</summary>
    public Task CompleteHeldTurnAsync(string status = "completed") =>
        NotifyAsync("turn/completed", new JsonObject {
            ["threadId"] = ThreadId,
            ["turn"]     = new JsonObject { ["id"] = _lastTurnId, ["status"] = status, ["items"] = new JsonArray() },
        }, _cts.Token);

    /// <summary>Pushes a notification no request asked for, as the app-server does for account state.</summary>
    public Task SendNotificationAsync(string method, JsonNode @params) => NotifyAsync(method, @params, _cts.Token);

    int _userItems;
    readonly List<JsonObject> _heldUserMessages = [];

    Task EchoUserMessageAsync(string? turnId, JsonElement @params, CancellationToken ct) {
        var item = new JsonObject {
            ["threadId"] = ThreadId, ["turnId"] = turnId,
            ["item"] = new JsonObject {
                ["type"] = "userMessage", ["id"] = "user-" + Interlocked.Increment(ref _userItems),
                ["content"] = JsonNode.Parse(@params.Arr("input")?.GetRawText() ?? "[]"),
            },
        };
        if (!HoldUserMessages) return NotifyAsync("item/completed", item, ct);
        lock (_heldUserMessages) _heldUserMessages.Add(item);
        return Task.CompletedTask;
    }

    public async Task ReleaseUserMessagesAsync() {
        List<JsonObject> held;
        lock (_heldUserMessages) { held = [.. _heldUserMessages]; _heldUserMessages.Clear(); }
        foreach (var item in held) await NotifyAsync("item/completed", item, _cts.Token);
    }

    async Task<JsonElement> ServerRequestAsync(string method, JsonNode @params, CancellationToken ct) {
        var id  = Interlocked.Increment(ref _nextServerId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _serverPending[id] = tcs;
        await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params.DeepClone() }, ct);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    Task RespondAsync(long id, JsonNode result, CancellationToken ct) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }, ct);

    Task RespondErrorAsync(long id, int code, string message, CancellationToken ct) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, ct);

    Task NotifyUsageAsync(string threadId, string? turnId, (long input, long output, long total) u, CancellationToken ct) {
        JsonObject Breakdown() => new() {
            ["inputTokens"] = u.input, ["cachedInputTokens"] = 0, ["outputTokens"] = u.output,
            ["reasoningOutputTokens"] = 0, ["totalTokens"] = u.total };

        return NotifyAsync("thread/tokenUsage/updated", new JsonObject {
            ["threadId"]   = threadId, ["turnId"] = turnId,
            ["tokenUsage"] = new JsonObject { ["total"] = Breakdown(), ["last"] = Breakdown() },
        }, ct);
    }

    Task NotifyAsync(string method, JsonNode @params, CancellationToken ct) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params }, ct);

    async Task WriteAsync(JsonNode frame, CancellationToken ct) {
        var bytes = Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n");
        await _writeGate.WaitAsync(ct);
        try {
            await _writeClient!.WriteAsync(bytes, ct);
            await _writeClient!.FlushAsync(ct);
        } finally {
            _writeGate.Release();
        }
    }

    static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static JsonArray TrustedKcapHooks() => HookData([
        ("sessionStart", "kcap hook --codex", "trusted", "sha256:a"),
        ("stop", "kcap hook --codex", "trusted", "sha256:b"),
        ("permissionRequest", "kcap hook --codex", "trusted", "sha256:c"),
    ]);

    public static JsonArray HookData(IReadOnlyList<(string evt, string cmd, string trust, string? hash)> hooks) {
        var arr = new JsonArray();
        foreach (var (evt, cmd, trust, hash) in hooks) {
            arr.Add(new JsonObject {
                ["key"] = $"/home/u/.codex/hooks.json:{evt}:0:0", ["eventName"] = evt,
                ["command"] = cmd, ["currentHash"] = hash, ["trustStatus"] = trust,
            });
        }
        return new JsonArray(new JsonObject { ["cwd"] = "/tmp/wt", ["hooks"] = arr, ["errors"] = new JsonArray(), ["warnings"] = new JsonArray() });
    }

    /// <summary>Completes once the input stream ends, as it does when the client closes stdin.</summary>
    public Task InputClosed => _loop;

    public async ValueTask DisposeAsync() {
        await _cts.CancelAsync();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }
        try { await Task.WhenAll(_handlers).WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }
        _writeGate.Dispose();
        _cts.Dispose();
    }
}
