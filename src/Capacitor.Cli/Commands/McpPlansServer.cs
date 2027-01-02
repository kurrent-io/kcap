using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Plans;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Plans;

namespace Capacitor.Cli.Commands;

/// <summary>MCP tools for the plan ledger: declare the plan, spec or design document a session works
/// from, declare and update its task list, and read the plan back. The document is read here, so
/// its hash and snapshot are the CLI's; the server keys it off the path and the workspace root the
/// same way discovery keys a repo file. Same stdio JSON-RPC loop as <see cref="McpWorkItemsServer"/>.</summary>
sealed class McpPlansServer(ConfigRoot config, ProfileContext profiles, TokenStore tokens, ICapacitorHttpClient http,
        TelemetryStartup startup, WorkingDirectory workdir, McpCaptureScope scope, TimeProvider time) {
    /// <summary>The server's per-artifact transport cap; a larger document is declared by hash only.</summary>
    internal const int MaxSnapshotBytes = 256 * 1024;

    /// <summary>The reserved plan id the server resolves to the session's most recently written plan.</summary>
    internal const string CurrentPlan = "current";

    McpHostServices Services => new(config, profiles, tokens, http, startup, time);

    public async Task<int> RunAsync() =>
        await McpServerHost.RunAsync("kcap-plans", "plans", [Toolset(await scope.IsOutOfScopeAsync())], Services);

    internal McpToolset Toolset(bool outOfScope) {
        // Resolved once, from the running harness rather than the inherited environment (see
        // HarnessRequesterContext): a relative document path is resolved against the directory the
        // harness is working in, and the repo root is what the path is keyed against.
        var cwd      = HarnessRequesterContext.ProjectDir() ?? workdir.Path;
        var repoRoot = GitRepository.FindRoot(cwd);

        return McpToolset.Http("plans", BuildToolsList(), Services,
            (id, request, client, baseUrl) => HandleToolCallAsync(id, request, client, baseUrl, cwd, repoRoot)) with {
            Instructions = InstructionsFor(outOfScope),
            // A task call addresses the plan that the call before it declared.
            OrderKey = McpStdioLoop.InArrivalOrder,
        };
    }

    internal const string ServerInstructions =
        "Use the kcap plans tools to keep the record of the plan this session executes. When you write or are " +
        "handed a plan, spec or design document, declare it with declare_plan_document. When a plan has " +
        "discrete steps, declare them with set_plan_tasks and record every status change with " +
        "update_plan_task; after context compaction, get_plan returns the list with its ids. Keep whatever " +
        "ledger your own workflow asks for as well. A kcap plan is for mid- to long-horizon work: a spec or " +
        "plan whose tasks take hours or span sessions. Don't record the short list of what you're doing in " +
        "the next few minutes.";

    /// <summary>A session outside the capture scope is never sent to the server, so it has no plan to declare against.</summary>
    internal const string OutOfScopeInstructions =
        "This session is outside kcap's capture scope and is not recorded, so it keeps no plan ledger: track its " +
        "plan and tasks with your harness's own tools.";

    internal static string InstructionsFor(bool outOfScope) => outOfScope ? OutOfScopeInstructions : ServerInstructions;

    internal async Task<string> HandleToolCallAsync(
            JsonNode   id,
            JsonObject request,
            HttpClient client,
            string     baseUrl,
            string     cwd,
            string?    repoRoot
        ) {
        var paramsNode = request["params"]?.AsObject();
        var toolName   = paramsNode?["name"]?.GetValue<string>();
        var arguments  = paramsNode?["arguments"]?.AsObject();

        if (toolName is null) {
            return McpResponses.Error(id, -32602, "Missing params.name");
        }

        try {
            return toolName switch {
                PlanToolNames.DeclareDocument => await DeclareAsync(id, client, baseUrl, arguments, cwd, repoRoot),
                PlanToolNames.SetTasks        => await SetTasksAsync(id, client, baseUrl, arguments),
                PlanToolNames.UpdateTask      => await UpdateTaskAsync(id, client, baseUrl, arguments),
                PlanToolNames.GetPlan         => await GetPlanAsync(id, client, baseUrl, arguments),
                _                             => throw new ArgumentException($"Unknown tool: {toolName}")
            };
        } catch (ArgumentException ex) {
            return McpResponses.ToolResult(id, $"Error: {ex.Message}", isError: true);
        } catch (HttpRequestException ex) {
            return McpResponses.ToolResult(id, $"Error: {ex.Message}", isError: true);
        }
    }

    /// <summary>Longer than a Claude plan-edit hook can hold the document, which is its 3 s timeout.</summary>
    internal TimeSpan DeclareLockWait { get; init; } = TimeSpan.FromSeconds(5);

    async Task<string> DeclareAsync(JsonNode id, HttpClient client, string baseUrl, JsonObject? args, string cwd, string? repoRoot) {
        var ledger   = new DeclaredDocumentLedger(config, time);
        var resolved = BuildDeclaration(args, cwd, repoRoot);

        // Under the lock an edit refresh cannot interleave, so the text read and the arguments
        // recorded are the last the server gets. Without it this declaration could land after a
        // newer refresh, so the agent is asked to retry instead.
        using var gate = await ledger.LockAsync(resolved.SessionId, resolved.Document.Path, DeclareLockWait);
        if (gate is null)
            return McpResponses.ToolResult(id, $"Error: {resolved.WirePath} is being refreshed after an edit; call declare_plan_document again.", isError: true);

        var declaration = BuildDeclaration(args, cwd, repoRoot);

        using var response = await client.PostAsync(DocumentsUrl(baseUrl), ToJsonContent(declaration.Body));
        if (response.IsSuccessStatusCode) ledger.Record(declaration.SessionId, declaration.Document, baseUrl);

        return await RelayAsync(id, response, baseUrl, body => AnnotateDeclaration(body, declaration));
    }

    async Task<string> SetTasksAsync(JsonNode id, HttpClient client, string baseUrl, JsonObject? args) {
        var body   = BuildSetTasksBody(args);
        var planId = OptionalPlanId(args) ?? CurrentPlan;

        using var response = await client.PostAsync($"{baseUrl}/api/plans/{Uri.EscapeDataString(planId)}/tasks", ToJsonContent(body));

        return await RelayAsync(id, response, baseUrl);
    }

    /// <summary>The update route answers with the task alone, so the plan is resolved first when the
    /// caller named none: the result must say which plan it acted on, and a session with no plan
    /// gets an error that names the fix rather than a bare 404.</summary>
    async Task<string> UpdateTaskAsync(JsonNode id, HttpClient client, string baseUrl, JsonObject? args) {
        var sessionId = McpSessionId.Resolve(args);
        var taskRef   = TaskRef(args);
        var body      = BuildUpdateBody(args, sessionId);
        var planId    = OptionalPlanId(args);

        if (planId is null) {
            using var current = await client.GetAsync(CurrentPlanUrl(baseUrl, sessionId));

            if (current.StatusCode == HttpStatusCode.NotFound)
                return McpResponses.ToolResult(id, NoPlanMessage(sessionId), isError: true);

            if (!current.IsSuccessStatusCode) return await RelayAsync(id, current, baseUrl);

            planId = ReadPlanId(await current.Content.ReadAsStringAsync())
                  ?? throw new ArgumentException("The server's current-plan response carries no plan_id.");
        }

        using var response = await client.PostAsync(
            $"{baseUrl}/api/plans/{Uri.EscapeDataString(planId)}/tasks/{Uri.EscapeDataString(taskRef)}", ToJsonContent(body));

        return await RelayAsync(id, response, baseUrl, task => new JsonObject {
            ["plan_id"] = planId,
            ["task"]    = TryParseObject(task) ?? (JsonNode)JsonValue.Create(task)
        }.ToJsonString());
    }

    async Task<string> GetPlanAsync(JsonNode id, HttpClient client, string baseUrl, JsonObject? args) {
        if (OptionalPlanId(args) is { } planId) {
            using var response = await client.GetAsync($"{baseUrl}/api/plans/{Uri.EscapeDataString(planId)}");

            return await RelayAsync(id, response, baseUrl);
        }

        var sessionId = McpSessionId.Resolve(args);

        using var current = await client.GetAsync(CurrentPlanUrl(baseUrl, sessionId));

        // A session on no plan is a valid answer, not a failure: the agent learns it has nothing
        // to recover and declares afresh.
        if (current.StatusCode == HttpStatusCode.NotFound)
            return McpResponses.ToolResult(id, EmptyPlan(sessionId));

        return await RelayAsync(id, current, baseUrl);
    }

    async Task<string> RelayAsync(JsonNode id, HttpResponseMessage response, string baseUrl, Func<string, string>? shape = null) {
        var body = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            return McpResponses.ToolResult(id, await AuthRejectionNotice.ForPersistentUnauthorizedAsync(tokens, profiles.Name, baseUrl, time), isError: true);

        if (!response.IsSuccessStatusCode)
            return McpResponses.ToolResult(id, $"Error: HTTP {(int)response.StatusCode} — {body}", isError: true);

        return McpResponses.ToolResult(id, shape is null ? body : shape(body));
    }

    internal static string CurrentPlanUrl(string baseUrl, string sessionId) =>
        $"{baseUrl}/api/plans/{CurrentPlan}?session_id={Uri.EscapeDataString(sessionId)}";

    internal static string NoPlanMessage(string sessionId) =>
        $"Error: session {sessionId} has no plan yet — declare a plan document with declare_plan_document or call set_plan_tasks first.";

    internal static string EmptyPlan(string sessionId) =>
        new JsonObject {
            ["plan_id"]    = null,
            ["session_id"] = sessionId,
            ["documents"]  = new JsonArray(),
            ["tasks"]      = new JsonArray(),
            ["progress"]   = new JsonObject { ["completed"] = 0, ["total"] = 0, ["total_known"] = false },
            ["message"]    = "No plan declared for this session yet."
        }.ToJsonString();

    static string AnnotateDeclaration(string body, PlanDocumentDeclaration declaration) {
        if (TryParseObject(body) is not { } result) return body;

        result["path"]              = declaration.WirePath;
        result["workspace_root"]    = declaration.WorkspaceRoot;
        result["content_bytes"]     = declaration.ContentBytes;
        result["snapshot_attached"] = declaration.SnapshotAttached;
        if (declaration.SnapshotOmitted is { } reason)
            result["message"] = $"{reason}: declared by hash only.";

        return result.ToJsonString();
    }

    static JsonObject? TryParseObject(string text) {
        try {
            return JsonNode.Parse(text) as JsonObject;
        } catch {
            return null;
        }
    }

    internal static string? ReadPlanId(string body) =>
        TryParseObject(body)?["plan_id"] is JsonValue v && v.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id) ? id : null;

    internal static string DocumentsUrl(string baseUrl) => $"{baseUrl}/api/plans/documents";

    static StringContent ToJsonContent(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    // Content is declared verbatim, so a snapshot must hash to what the server stores: a file that
    // is not valid UTF-8 goes by hash alone rather than as a replacement-character rendering.
    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static PlanDocumentDeclaration BuildDeclaration(JsonObject? args, string cwd, string? repoRoot) {
        var sessionId = McpSessionId.Resolve(args);
        var kind      = McpToolArguments.RequireString(args, "kind");
        var rawPath   = McpToolArguments.RequireString(args, "path");
        var named     = McpToolArguments.OptionalString(args, "workspace_root");
        var baseDir   = named is null ? cwd : Path.GetFullPath(named, cwd);
        var checkout  = named is null ? DocumentCheckout(Path.GetFullPath(rawPath, baseDir), repoRoot, cwd) : NamedCheckout(named, baseDir);
        var fullPath  = ContainedPath(rawPath, baseDir, checkout);

        if (!File.Exists(fullPath))
            throw new ArgumentException($"'{rawPath}' does not exist (resolved against {baseDir}).");

        // A file in the session's own checkout, under any spelling of it, goes root-relative, keyed as
        // discovery keys it; one in another checkout goes absolute, which lets the server key it there.
        var ownCheckout = PathComparison.Equal(CanonicalPath.Resolve(checkout), CanonicalPath.Resolve(repoRoot ?? cwd));
        var keyRoot     = ownCheckout ? repoRoot : checkout;
        string Wire(string path) => ownCheckout ? WirePath(path, repoRoot is null ? null : checkout) : path;

        var (hash, snapshot, length) = ReadDocument(fullPath);
        var wirePath = Wire(fullPath);

        var body = new JsonObject {
            ["session_id"]     = sessionId,
            ["kind"]           = kind,
            ["path"]           = wirePath,
            ["workspace_root"] = keyRoot,
            ["content_hash"]   = hash
        };

        string? omitted = null;

        if (snapshot is null) {
            omitted = $"Content exceeds {MaxSnapshotBytes} bytes";
        } else {
            try {
                body["content"] = StrictUtf8.GetString(snapshot);
            } catch (DecoderFallbackException) {
                omitted = "Content is not valid UTF-8";
            }
        }

        var arguesFrom = McpToolArguments.OptionalString(args, "argues_from") is { } rawArguesFrom ? Path.GetFullPath(rawArguesFrom, baseDir) : null;
        if (arguesFrom is not null)
            body["argues_from"] = Wire(arguesFrom);

        var workItemId = McpToolArguments.OptionalString(args, "work_item_id");
        if (workItemId is not null)
            body["work_item_id"] = workItemId;

        if (OptionalPlanId(args) is { } planId)
            body["plan_id"] = planId;

        var document = new DeclaredDocument(fullPath, kind, arguesFrom, workItemId, cwd, repoRoot, named is null ? null : checkout);
        return new(body, sessionId, document, wirePath, keyRoot, length, omitted);
    }

    /// <summary>The checkout a declared file is bounded by: the session's own, unless the file sits in
    /// a different working tree of the same repository — a linked worktree, which may be nested inside
    /// the session's checkout or beside it. A file anywhere else stays bounded by the session's checkout,
    /// which refuses it.</summary>
    static string DocumentCheckout(string fullPath, string? repoRoot, string cwd) {
        var own = repoRoot ?? cwd;
        if (repoRoot is null || Path.GetDirectoryName(fullPath) is not { } dir || GitRepository.FindRoot(dir) is not { } holder) return own;
        if (PathComparison.Equal(holder, repoRoot)) return own;

        var common = GitRepository.ResolveCommonDir(holder);
        return common is not null && PathComparison.Equal(common, GitRepository.ResolveCommonDir(repoRoot) ?? "") ? holder : own;
    }

    /// <summary>A checkout the agent named: the git working tree holding that directory, of whatever
    /// repository, since the agent may work in several.</summary>
    static string NamedCheckout(string named, string directory) {
        if (!Directory.Exists(directory))
            throw new ArgumentException($"workspace_root '{named}' is not a directory.");

        return GitRepository.FindRoot(directory)
            ?? throw new ArgumentException($"workspace_root '{named}' is not inside a git working tree.");
    }

    /// <summary>Bound on link hops while resolving a declared path; a chain deeper than this is a
    /// cycle or an attack, either way refused.</summary>
    const int MaxLinkHops = 32;

    /// <summary>Resolves the declared path and refuses one that leaves the project — by an absolute
    /// path, a <c>..</c> segment, or a symlink anywhere below the boundary — before a byte of it is
    /// read: the server rejects such a path too, but only after the content has reached it.</summary>
    internal static string ContainedPath(string rawPath, string cwd, string boundary) {
        var fullPath = Path.GetFullPath(rawPath, cwd);

        if (!IsInside(fullPath, boundary))
            throw new ArgumentException(
                $"'{rawPath}' is outside the project root ({boundary}); only files under it or in another worktree of its repository "
              + "can be declared. For a file in another checkout you work in, pass that checkout as workspace_root.");

        // Both sides are resolved the way the kernel opens them, so a link above the root (macOS's
        // /var → /private/var) cancels out and only a link that leaves the tree remains.
        if (!IsInside(ResolveLinks(fullPath, rawPath), ResolveLinks(boundary, rawPath)))
            throw new ArgumentException($"'{rawPath}' links outside the project root ({boundary}); only files under it can be declared.");

        return fullPath;
    }

    /// <summary>The path with every link resolved, walked as the kernel opens it: one raw component
    /// at a time from the filesystem root, <c>..</c> applied to the canonical directory reached so
    /// far, and a link's raw target spliced in unnormalized — so a <c>..</c> inside a target climbs
    /// out of whatever the link before it resolved to, never out of a lexical stand-in.</summary>
    static string ResolveLinks(string absolutePath, string rawPath) {
        var current = Path.GetPathRoot(absolutePath)!;
        var pending = new Queue<string>(RawComponents(absolutePath[current.Length..]));
        var hops    = 0;

        while (pending.Count > 0) {
            var component = pending.Dequeue();

            if (component == ".") continue;

            if (component == "..") {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var candidate = Path.Combine(current, component);
            FileSystemInfo node = Directory.Exists(candidate) ? new DirectoryInfo(candidate) : new FileInfo(candidate);

            if (node.LinkTarget is not { } target) {
                current = candidate;
                continue;
            }

            if (++hops > MaxLinkHops)
                throw new ArgumentException($"'{rawPath}' links too deeply to resolve.");

            if (Path.IsPathFullyQualified(target)) {
                current = Path.GetPathRoot(target)!;
                target  = target[current.Length..];
            } else if (Path.IsPathRooted(target)) {
                // Windows only: `\x\y` stays on the volume the link sits on, and `D:x` (relative to
                // another drive's current directory) has no resolution worth trusting.
                if (Path.GetPathRoot(target)!.Length > 1)
                    throw new ArgumentException($"'{rawPath}' links through a drive-relative target, which cannot be resolved safely.");

                current = Path.GetPathRoot(current)!;
            }

            pending = new Queue<string>(RawComponents(target).Concat(pending));
        }

        return current;
    }

    static IEnumerable<string> RawComponents(string path) =>
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    static bool IsInside(string path, string root) {
        var relative = Path.GetRelativePath(root, path);

        return relative != ".." && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith("../", StringComparison.Ordinal);
    }

    /// <summary>Root-relative with forward slashes when the file is inside the repo, so the server
    /// keys it exactly as discovery keys the same file; the absolute path otherwise, which the
    /// server accepts only when its own captured root contains it.</summary>
    internal static string WirePath(string fullPath, string? repoRoot) {
        if (repoRoot is null || !IsInside(fullPath, repoRoot)) return fullPath;

        var relative = Path.GetRelativePath(repoRoot, fullPath);

        return relative == "." ? fullPath : relative.Replace('\\', '/');
    }

    /// <summary>The hash of the whole file and, only when it fits the cap, its bytes: a large file
    /// is hashed from the stream so the long-lived server never holds more than the cap. Shared-read
    /// so the agent that just wrote the document is never denied its own write handle.</summary>
    static (string Hash, byte[]? Snapshot, long Length) ReadDocument(string path) {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var length = stream.Length;

        if (length > MaxSnapshotBytes)
            return (Convert.ToHexStringLower(SHA256.HashData(stream)), null, length);

        var bytes = new byte[length];
        stream.ReadExactly(bytes);

        return (Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes, length);
    }

    internal static JsonObject BuildSetTasksBody(JsonObject? args) {
        var body = new JsonObject { ["session_id"] = McpSessionId.Resolve(args) };

        if (args is null || !args.TryGetPropertyValue("tasks", out var node) || node is null)
            throw new ArgumentException("'tasks' is required.");

        if (node is not JsonArray array) throw new ArgumentException("'tasks' must be an array of task objects.");

        var tasks = new JsonArray();

        foreach (var element in array) {
            if (element is not JsonObject task)
                throw new ArgumentException("'tasks' must contain only objects, each with a 'title'.");

            var entry = new JsonObject { ["title"] = McpToolArguments.RequireString(task, "title") };

            if (McpToolArguments.OptionalString(task, "task_id") is { } taskId) entry["task_id"] = taskId;
            if (McpToolArguments.OptionalString(task, "status") is { } status) entry["status"] = status;
            if (McpToolArguments.OptionalString(task, "note") is { } note) entry["note"] = note;

            // Cast to JsonNode so the non-generic Add(JsonNode?) overload is chosen —
            // the generic Add<T>(T) trips IL2026/IL3050 under AOT (see AGENTS.md).
            tasks.Add((JsonNode?)entry);
        }

        body["tasks"] = tasks;

        return body;
    }

    internal static JsonObject BuildUpdateBody(JsonObject? args, string sessionId) {
        var body = new JsonObject {
            ["session_id"] = sessionId,
            ["status"]     = McpToolArguments.RequireString(args, "status")
        };

        if (McpToolArguments.OptionalString(args, "note") is { } note) body["note"] = note;

        return body;
    }

    /// <summary>The route segment naming the task: its id, or its 1-based ordinal.</summary>
    internal static string TaskRef(JsonObject? args) {
        var taskId     = McpToolArguments.OptionalString(args, "task_id");
        var hasOrdinal = McpToolArguments.TryReadInt(args, "ordinal", out var ordinal);

        if (taskId is not null && hasOrdinal) throw new ArgumentException("Pass either 'task_id' or 'ordinal', not both.");
        if (taskId is not null) return ValidId(taskId, "task_id");
        if (hasOrdinal) return ordinal > 0 ? ordinal.ToString(CultureInfo.InvariantCulture) : throw new ArgumentException("'ordinal' must be a positive integer.");

        throw new ArgumentException("Pass 'task_id' or 'ordinal' to name the task.");
    }

    internal static string? OptionalPlanId(JsonObject? args) =>
        McpToolArguments.OptionalString(args, "plan_id") is { } id ? ValidId(id, "plan_id") : null;

    // `.` is unreserved, so escaping leaves a dot segment intact and URI normalization would walk
    // it out of the route.
    static string ValidId(string id, string key) =>
        id is "." or ".." ? throw new ArgumentException($"'{key}' is not a valid id.") : id;

    /// <summary>Null for a present but wrong-shaped <c>method</c> instead of throwing — a malformed
    /// request must yield an invalid-request response, never terminate the stdio loop.</summary>
    internal static string? DecodeMethod(JsonObject request) {
        try {
            return request["method"]?.GetValue<string>();
        } catch {
            return null;
        }
    }

    internal static McpTool[] BuildToolsList() => [
        new(PlanToolNames.DeclareDocument,
            "Declare the plan, spec or design document this session works from. Call it when you write such a "
          + "document or are handed one. The file is read locally; its SHA-256 and, up to 256 KB, its content go "
          + "to the kcap server this session is recorded to — the one `kcap login` signed in to, which "
          + "already holds the session's transcript — keyed by path against the git repository root. Nothing is "
          + "published anywhere else. Returns plan_id, document_key and whether the plan was created; declaring "
          + "the same document again attaches this session to the same plan and replaces the stored copy with the "
          + "file's current text, so declare it again whenever you change it. A document declared after set_plan_tasks, "
          + "or from another checkout of a document the session's plan already holds, joins the session's current plan.",
            new("object", new() {
                ["kind"]           = new("string", "One of 'plan', 'spec' or 'design'."),
                ["path"]           = new("string", "Path to the document, absolute or relative to the project directory (or to workspace_root when given)."),
                ["argues_from"]    = new("string", "Path of the document this one argues from — the spec a plan implements, or the design a spec refines — so both land on one plan."),
                ["work_item_id"]   = new("string", "Work item the plan belongs to, when known."),
                ["plan_id"]        = new("string", "Plan to attach the document to — the plan you are continuing, when you declare its document from a different checkout. Omit to let the document find or start its plan."),
                ["workspace_root"] = new("string", "The checkout the document is in, when it is not the project directory — a worktree or clone you work in. Defaults to the project directory, or to the worktree an absolute path lies in."),
                ["session_id"]     = new("string", "Session to attach. Defaults to the session this server runs in when omitted.")
            }, ["kind", "path"]), McpToolAnnotations.Upsert),
        new(PlanToolNames.SetTasks,
            "Declare the plan's task list as a full ordered snapshot, replacing the declared list. Call it when a "
          + "plan has discrete steps, and again — with the whole list — when the steps change. An entry carrying a "
          + "task_id the plan already knows keeps it; the rest are minted. Without plan_id the session's current "
          + "plan is used, and a session with no plan gets one created. Returns the tasks with their ids and ordinals.",
            new("object", new() {
                ["tasks"]      = new("array", "The complete ordered task list.",
                    new("object", "A task: {title, task_id?, status?: pending|in_progress|completed|skipped|blocked, note?}. skipped is a task dropped "
                      + "on purpose; blocked is one waiting on something outside the plan, and its note names what it waits on.")),
                ["plan_id"]    = new("string", "Plan to write to. Defaults to the session's current plan."),
                ["session_id"] = new("string", "Session making the declaration. Defaults to the session this server runs in when omitted.")
            }, ["tasks"]), McpToolAnnotations.Replace),
        new(PlanToolNames.UpdateTask,
            "Record one task's status transition — call it every time a task starts, finishes, is skipped or becomes blocked. Name "
          + "the task by task_id (from set_plan_tasks or get_plan) or by its 1-based ordinal. Without plan_id the "
          + "session's current plan is used. The result names the plan it acted on.",
            new("object", new() {
                ["task_id"]    = new("string", "The task's id."),
                ["ordinal"]    = new("integer", "The task's 1-based position, as an alternative to task_id."),
                ["status"]     = new("string", "One of 'pending', 'in_progress', 'completed', 'skipped' or 'blocked'. 'skipped' is a task dropped on purpose; "
                                                + "'blocked' is one waiting on something outside the plan, and its note names what it waits on."),
                ["note"]       = new("string", "Optional note on the transition — why a task was skipped, what a blocked task waits on."),
                ["plan_id"]    = new("string", "Plan the task belongs to. Defaults to the session's current plan."),
                ["session_id"] = new("string", "Session recording the change. Defaults to the session this server runs in when omitted.")
            }, ["status"]), McpToolAnnotations.Upsert),
        new(PlanToolNames.GetPlan,
            "Read a plan back: its documents, tasks with status and source, and progress. Call it to recover the "
          + "task list after context compaction instead of re-reading a ledger file. Without plan_id the session's "
          + "current plan is returned; a session with no plan gets an empty result, not an error.",
            new("object", new() {
                ["plan_id"]    = new("string", "Plan to read. Defaults to the session's current plan."),
                ["session_id"] = new("string", "Session whose current plan to read. Defaults to the session this server runs in when omitted.")
            }, []), McpToolAnnotations.Read)
    ];
}
