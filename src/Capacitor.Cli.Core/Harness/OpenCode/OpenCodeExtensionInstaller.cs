namespace Capacitor.Cli.Core.Harness.OpenCode;

/// <summary>
/// Installs / removes kcap's live-ingest plugin for SST OpenCode.
/// OpenCode has no shell hooks, so — like Pi — kcap ships a TypeScript plugin
/// file (<c>~/.config/opencode/plugins/kcap.ts</c>) that OpenCode auto-discovers
/// and loads in-process. The plugin bridges OpenCode's event bus to the kcap CLI:
/// on <c>session.created</c> it shells <c>kcap hook --opencode --event session-start</c>
/// (which POSTs lifecycle + spawns the transcript watcher), and on
/// <c>session.idle</c> it fetches the session's full messages via the injected SDK
/// <c>client</c> and appends them as native <c>{info,parts}</c> JSONL lines to the
/// file the watcher tails. OpenCode v2 loads the default export's <c>setup</c> instead, which appends each
/// session message as it settles; the file needs OpenCode v1 1.18.29 or newer (<see cref="OpenCodeVersionFloor"/>).
///
/// <para><see cref="ExtensionContent"/> is the single source of truth for the
/// installed file (embedding it as a const keeps NativeAOT happy — no manifest
/// resource reflection). A version marker beside it gates the upgrade-time
/// refresh, mirroring <see cref="Pi.PiExtensionInstaller"/>.</para>
/// </summary>
public static class OpenCodeExtensionInstaller {
    public const string MarkerFileName = ".kcap-extension-version";

    /// <summary>
    /// The kcap OpenCode plugin. Dependency-free (only <c>node:</c> builtins,
    /// available in Bun) so it works in airgapped installs with no npm registry,
    /// and untyped (<c>any</c>) so it carries no runtime dependency on
    /// <c>@opencode-ai/sdk</c> / <c>@opencode-ai/plugin</c> types. Fail-safe — every
    /// handler swallows errors so a kcap/server hiccup never disrupts the session.
    /// </summary>
    public const string ExtensionContent =
        """
        // kcap.ts — kcap live-ingest plugin for SST OpenCode.
        //
        // Installed by `kcap setup` / `kcap plugin install --opencode` into
        // ~/.config/opencode/plugins/kcap.ts, which OpenCode auto-loads in-process.
        // OpenCode has no shell hooks, so this plugin bridges OpenCode's event bus to
        // the kcap CLI:
        //   - session.created → `kcap hook --opencode --event session-start ...`, which
        //     POSTs /hooks/session-start/opencode and spawns the transcript watcher
        //     (vendor=opencode) tailing the JSONL file this plugin writes. The watcher
        //     synthesizes session-end when the opencode process exits (Kiro pattern).
        //   - session.idle → fetch the session's full messages via the injected SDK
        //     client and append any new {info,parts} as JSONL lines to that file; the
        //     watcher streams them. The server's OpenCodeTranscriptNormalizer dedupes by
        //     deterministic part id, so re-appending an updated message is safe.
        //   - tool.execute.before → a kcap MCP call that names no session_id gets the calling session's.
        //
        // OpenCode v2 loads the default export's setup instead (see the v2 section at the end): it records
        // the session lifecycle, titles, the memory index, the session_id stamp and each message as it settles.
        // Under a server shared across sessions it also keeps a heartbeat per session, which kcap ends on idle, and
        // starts again a session kcap marked ended.
        //
        // Dependency-free (only node: builtins) and fail-safe by default.

        import { appendFileSync, existsSync, mkdirSync, renameSync, rmSync, writeFileSync } from "node:fs"
        import { homedir } from "node:os"
        import { join, dirname } from "node:path"

        const MEMORY_MARKER = "<!-- kcap-memory-index:v1 -->"
        // kcap MCP tools, as `<server>_<tool>`, whose optional session_id names the CALLING session.
        // Elsewhere it is a filter or a session to read, which a default would silently narrow or
        // replace; close_loose_end treats a session it defaulted differently from one it was given.
        // OpenCode v2 presents the same names, including for calls made inside Code Mode's execute.
        const CALLER_SESSION_TOOLS = new Set([
          "kcap-workitems_declare_work_item", "kcap-workitems_get_session_work_items",
          "kcap-workitems_detach_work_item", "kcap-workitems_declare_work_incomplete",
          "kcap-workitems_list_session_work", "kcap-workitems_get_context",
          "kcap-workitems_publish", "kcap-workitems_leave_work",
          "kcap-workitems_declare_loose_end",
          "kcap-workitems_claim_loose_end", "kcap-workitems_release_loose_end",
          "kcap-plans_declare_plan_document", "kcap-plans_set_plan_tasks",
          "kcap-plans_update_plan_task", "kcap-plans_get_plan",
          "kcap-flows_start_agent", "kcap-flows_get_flow_status", "kcap-flows_get_review_flow_status",
        ])

        // OpenCode v1 also calls the v2 setup, after server and with a partial context. The first API
        // to start owns the process, so a session is never started by both.
        let api: "v1" | "v2" | undefined

        // `.quiet()` keeps the child's output off OpenCode's own stdio while still handing it back:
        // session-start uses stdout as a DATA channel for the team-memory fragment. Bounded so a hung
        // kcap can never stall OpenCode.
        function kcapRunner($: any) {
          return async (args: string[]): Promise<string> => {
            try {
              const res: any = await Promise.race([
                $`kcap ${args}`.quiet().nothrow(),
                new Promise((res) => setTimeout(() => res(null), 10000)),
              ])
              const out = res?.stdout
              return typeof out === "string" ? out : out ? out.toString() : ""
            } catch {
              return ""
            }
          }
        }

        export const KcapPlugin = async ({ client, $, directory }: any) => {
          if (api === "v2") return {}
          api = "v1"
          const dir = join(homedir(), ".cache", "kcap", "opencode")
          const file = (sid: string) => join(dir, sid + ".jsonl")
          // Subagents run as child sessions; their {info,parts} go in a nested dir beside
          // the parent file (<dir>/<parent>/<child>.jsonl) that the kcap watcher scans and
          // streams with the child's agent_id → AgentSubsession-*.
          const childFile = (parent: string, child: string) => join(dir, parent, child + ".jsonl")
          const started = new Set<string>()
          const children = new Set<string>()           // known subagent (child) session ids — skip top-level
          const written = new Map<string, Set<string>>()
          const flushedChildren = new Set<string>()     // child ids whose COMPLETE transcript has been written
          // child id → { content key, ms it has been UNCHANGED }: gates the last-resort flush on a
          // STABLE transcript, so a still-streaming markerless child is never flushed mid-stream.
          const childFirstSeen = new Map<string, { key: string; since: number }>()

          // Team-memory index, keyed by TOP-LEVEL session id. The value is whatever
          // `kcap hook --opencode --event session-start` printed on stdout: the fragment, or "" when
          // there is none. kcap owns every decision behind it (auth, scope, byte budget) — this plugin
          // never talks to the server and never renders anything. A new process starts empty, and kcap
          // serves the fragment again on that process's first start.
          const memory = new Map<string, string>()
          // In-flight CLASSIFY+START per session id, published synchronously by ensureStarted so a
          // chat.system.transform racing it has something to await rather than concluding there is
          // nothing in flight.
          const pendingStart = new Map<string, Promise<boolean>>()
          const MEMORY_MAX_SESSIONS = 64      // bounded: never an unbounded process-global map
          // Matches runKcap's own 10s ceiling. Only ever paid on a session's FIRST request, and only
          // while the start is genuinely still running — a shorter bound would silently give up on a
          // slow-but-healthy fetch and leave the session without its index until the next start.
          const MEMORY_WAIT_MS = 10000
          // Cold-start attempts per session from the TRANSFORM path, and why it is bounded: a session
          // whose classification keeps failing never reaches start(), so `started` never records it and
          // the transform would re-trigger classify on EVERY model request, forever. The event path is
          // unaffected (session.idle retries there as designed) — this bounds only the request-path
          // healing, which exists for a plugin loaded mid-session and has no business retrying
          // indefinitely. Found by review tracing the `!started.has(sid)` guard.
          const MEMORY_COLD_START_ATTEMPTS = 3
          const coldStarts = new Map<string, number>()
          const TITLE_MAX_SESSIONS = 64
          const lastTitle = new Map<string, string>()   // dedupes session.updated noise per session

          // Bounded like the memory cache: most sessions end without a session.deleted. Re-inserting keeps the most
          // recently titled sessions; an evicted one only writes its title line again.
          function rememberTitle(id: string, title: string) {
            lastTitle.delete(id)
            if (lastTitle.size >= TITLE_MAX_SESSIONS) {
              const oldest = lastTitle.keys().next()
              if (!oldest.done) lastTitle.delete(oldest.value)
            }
            lastTitle.set(id, title)
          }

          function rememberMemory(sid: string, fragment: string) {
            if (!fragment) return
            // VALIDATE before trusting: only stdout that actually opens with the marker is a memory
            // fragment. Without this, any future line some other code path prints on this command's
            // stdout would be appended to the model's system prompt verbatim, which is both a
            // correctness and a content problem — stdout is a data channel here, and a data channel
            // needs a shape.
            if (!fragment.startsWith(MEMORY_MARKER)) return
            // A repeated start returning nothing must not erase a fragment already cached.
            if (memory.has(sid)) return
            // Cheap bound: drop the oldest insertion (Map preserves insertion order).
            if (memory.size >= MEMORY_MAX_SESSIONS) {
              const oldest = memory.keys().next()
              if (!oldest.done) memory.delete(oldest.value)
            }
            memory.set(sid, fragment)
          }

          const runKcap = kcapRunner($)

          // Classify a session: "child" (a subagent — never ingest as top-level), "top"
          // (no parent), or "unknown" (a transient session.get failure left it ambiguous).
          // NEVER start a top-level session on "unknown" — that is exactly the case that would
          // misfile a child as BOTH a top-level session AND a subagent. Only a SUCCESSFUL
          // session.get with no parent proves top-level; otherwise defer to the next idle
          // (session.created carries parentID only for some children, and session.idle never
          // does, so the SDK is the authority).
          async function classify(sid: string, info?: any): Promise<"child" | "top" | "unknown"> {
            if (children.has(sid)) return "child"
            if (info?.parentID) { children.add(sid); return "child" }
            try {
              const s: any = await client.session.get({ path: { id: sid } })
              const parentId = s?.parentID ?? s?.data?.parentID
              if (parentId) { children.add(sid); return "child" }
              return "top"
            } catch {
              // session.get failed — FAIL CLOSED: stay "unknown" and DEFER. Never promote an
              // ambiguous id to top-level: a misfiled child gets double-ingested (a top-level file
              // AND a nested subagent file) and can't be cleanly un-ingested, whereas a real
              // top-level session just waits for session.get to recover (and if the SDK is
              // unreachable, fetching its transcript would fail too — nothing is lost by waiting).
              return "unknown"
            }
          }

          // Per-message dedup key. parts.length catches new parts streaming in; the
          // terminal-tool count catches a tool part transitioning to completed/error WITHOUT
          // the part count changing — the server skips non-terminal tool snapshots and keeps
          // the FIRST append per prt_ id, so the completed snapshot MUST be re-appended under a
          // new key to be ingested. (Text/reasoning are final by session.idle = turn end.)
          function dedupeKey(m: any) {
            const parts: any[] = m?.parts ?? []
            let terminalTools = 0
            for (const p of parts) {
              const st = p?.state?.status
              if (p?.type === "tool" && (st === "completed" || st === "error")) terminalTools++
            }
            return (m?.info?.id ?? "") + ":" + parts.length + ":" + terminalTools
          }

          async function start(sid: string, info?: any) {
            if (started.has(sid)) return
            started.add(sid)
            try { mkdirSync(dir, { recursive: true }); appendFileSync(file(sid), "") } catch {}
            // --memory-contract declares that THIS plugin captures and delivers the command's stdout.
            // A binary that understands it only then fetches the index; an older plugin, which
            // discards stdout, sends no flag and the binary fetches nothing nobody will deliver.
            const args = ["hook", "--opencode", "--event", "session-start", "--session", sid,
                          "--file", file(sid), "--memory-contract", "1"]
            const cwd = info?.directory ?? directory
            if (cwd) args.push("--cwd", String(cwd))
            if (info?.version) args.push("--version", String(info.version))
            rememberMemory(sid, (await runKcap(args)).trim())
          }

          // Classification + start for one session, as ONE awaitable whose in-flight marker is
          // published SYNCHRONOUSLY — before the classify's first await — so a chat.system.transform
          // firing between session.created and the end of classification finds it. Resolves true once
          // the session is proven top-level and its start has run.
          //
          // That synchronous publication is the whole point, and its absence was a real defect: an
          // earlier revision set the marker inside start(), which only runs AFTER classify resolves.
          // OpenCode publishes session.created and then issues the first LLM request, so the transform
          // reliably landed in the window where classification was still in flight, saw no pending
          // start, and declined to inject. On a one-turn `opencode run` — the shape the live cert
          // uses — that meant the session never received its index at all, and because it is a race it
          // presented as intermittent rather than broken. Caught by the live cert, not by unit tests.
          function ensureStarted(sid: string, info?: any): Promise<boolean> {
            const existing = pendingStart.get(sid)
            if (existing) return existing

            const gate = (async () => {
              if (await classify(sid, info) !== "top") return false
              await start(sid, info)
              return true
            })()

            pendingStart.set(sid, gate)
            // Cleared on settle, which is exactly when `memory` has been populated (or proven empty),
            // so a later transform reads the cache rather than waiting on a finished promise.
            const clear = () => pendingStart.delete(sid)
            gate.then(clear, clear)
            return gate
          }

          async function fetchMessages(sid: string): Promise<any[]> {
            try {
              const res: any = await client.session.messages({ path: { id: sid } })
              return Array.isArray(res) ? res : (res?.data ?? [])
            } catch {
              return []
            }
          }

          // `opencode run` sends its message with every argument that contains a space re-quoted, its
          // own quotes backslash-escaped, so a prompt given as one argument is stored inside quotes the
          // user never typed. Pairs of [stored form, typed argument] for this process's run arguments.
          function quotedRunArgs(): [string, string][] {
            try {
              const argv: any[] = (globalThis as any).process?.argv ?? []
              const at = argv.indexOf("run")
              if (at < 0) return []
              return argv.slice(at + 1)
                .filter((a: any) => typeof a === "string" && a.includes(" "))
                .map((a: string) => ['"' + a.replace(/"/g, '\\"') + '"', a] as [string, string])
            } catch {
              return []
            }
          }
          const runArgs = quotedRunArgs()
          // A resumed `run --session` lists the session's earlier messages too; only this run's own are rewritten.
          const loadedAt = Date.now()

          // Only text that is exactly one such argument is unwrapped, alone or followed by the piped
          // stdin run appends after a newline; a quote inside a longer message is the user's own.
          function unquoteRunPrompt(text: string): string {
            for (const [stored, typed] of runArgs) {
              if (text === stored) return typed
              if (text.startsWith(stored + "\n")) return typed + text.slice(stored.length)
            }
            return text
          }

          // A copy, never the SDK's objects; prt_ ids are untouched, so the server's dedup is unchanged.
          function recordedParts(m: any): any[] {
            const parts: any[] = m?.parts ?? []
            if (runArgs.length === 0 || m?.info?.role !== "user") return parts
            if (!(Number(m?.info?.time?.created) >= loadedAt)) return parts
            return parts.map((p: any) => {
              if (p?.type !== "text" || p?.synthetic === true || typeof p?.text !== "string") return p
              const text = unquoteRunPrompt(p.text)
              return text === p.text ? p : { ...p, text }
            })
          }

          // Appends the not-yet-written {info,parts} lines. A key is marked seen only after the append
          // succeeds, so a failed write is retried by a later flush. Returns false iff the append threw.
          function writeMessages(targetFile: string, msgs: any[]): boolean {
            const seen = written.get(targetFile) ?? new Set<string>()
            written.set(targetFile, seen)
            const pending: { key: string; line: string }[] = []
            for (const m of msgs) {
              if (!m?.info?.id) continue
              const key = dedupeKey(m)
              if (seen.has(key)) continue
              pending.push({ key, line: JSON.stringify({ info: m.info, parts: recordedParts(m) }) })
            }
            if (pending.length === 0) return true
            try {
              mkdirSync(dirname(targetFile), { recursive: true })
              appendFileSync(targetFile, pending.map((p) => p.line).join("\n") + "\n")
            } catch {
              return false // append failed — leave keys unseen so a later flush retries
            }
            for (const p of pending) seen.add(p.key)
            return true
          }

          // The spawned child session id carried on a `task` tool part — alias-tolerant so a small
          // upstream metadata-key rename can't silently drop the child (it would otherwise hit the
          // fallback below, never permanent loss, but prefer the durable signal).
          function taskChildId(part: any): string | undefined {
            const md = part?.state?.metadata
            return md?.sessionId ?? md?.sessionID ?? md?.session_id
          }

          // Child ids whose spawning `task` tool part on the PARENT is terminal (completed/error)
          // — a DURABLE "subagent finished" signal, not the assumed "parent only idles once the
          // task returned". Scans the parent messages ALREADY fetched this idle (no 2nd fetch).
          function completedChildIds(parentMsgs: any[]): Set<string> {
            const done = new Set<string>()
            for (const m of parentMsgs) {
              for (const p of (m?.parts ?? [])) {
                if (p?.type !== "tool" || p?.tool !== "task") continue
                const st = p?.state?.status
                const cid = taskChildId(p)
                if (cid && (st === "completed" || st === "error")) done.add(cid)
              }
            }
            return done
          }

          // "Structurally at rest" = every tool part terminal AND the latest message is an assistant
          // message (no turn in flight). A necessary precondition for completeness, and the only
          // state in which the last-resort time bound may flush (so it never writes mid-stream).
          function structurallyAtRest(msgs: any[]): boolean {
            if (msgs.length === 0) return false
            for (const m of msgs) {
              for (const p of (m?.parts ?? [])) {
                if (p?.type === "tool") {
                  const st = p?.state?.status
                  if (st !== "completed" && st !== "error") return false
                }
              }
            }
            return msgs[msgs.length - 1]?.info?.role === "assistant"
          }

          // True once a child session is COMPLETE: structurally at rest AND its final assistant turn
          // carries an end-of-turn marker — info.finish / info.time.completed, OR a structural
          // `step-finish` part (OpenCode emits one to close a completed step even when the info
          // markers are absent). A child's transcript is never written until complete, so a
          // still-streaming child's partial text/reasoning is never the first (and, by the server's
          // keep-first, permanent) append for its prt_ ids. A bare idle count is NOT a signal.
          function childComplete(msgs: any[]): boolean {
            if (!structurallyAtRest(msgs)) return false
            const last = msgs[msgs.length - 1]
            if (last?.info?.finish != null || last?.info?.time?.completed != null) return true
            return (last?.parts ?? []).some((p: any) => p?.type === "step-finish")
          }

          // A cheap fingerprint of a child's transcript that changes whenever ANY content is appended
          // or a tool turns terminal — last message id, total part count, terminal-tool count, and the
          // final message's text length. The last-resort flush requires this to stay UNCHANGED across
          // the whole window, so a child still streaming text (growing text length) keeps resetting
          // the window and is never flushed mid-stream — even with every end-of-turn marker absent.
          function stabilityKey(msgs: any[]): string {
            const last = msgs[msgs.length - 1]
            let parts = 0, termTools = 0
            for (const m of msgs) {
              const ps = m?.parts ?? []
              parts += ps.length
              for (const p of ps) {
                if (p?.type === "tool") {
                  const st = p?.state?.status
                  if (st === "completed" || st === "error") termTools++
                }
              }
            }
            let textLen = 0
            for (const p of (last?.parts ?? [])) textLen += (typeof p?.text === "string" ? p.text.length : 0)
            return (last?.info?.id ?? "") + "|" + parts + "|" + termTools + "|" + textLen
          }

          // Last-resort flush window: a child that is structurally at rest but carries NO end-of-turn
          // marker AND has no terminal parent-`task` is flushed once its transcript has stayed
          // UNCHANGED (stabilityKey) this long — so a completed child can NEVER be deferred forever,
          // while a child still streaming (a non-terminal tool, a non-assistant last message, OR
          // growing text that keeps resetting the key) is still never written. ~Impossible for real
          // OpenCode (completed turns carry step-finish); a guarantee if the markers ever change.
          const LAST_RESORT_MS = 120000

          // On the parent's idle, stream COMPLETE child sessions (subagents) into the nested dir the
          // watcher scans. A child is flushed once proven complete — by its OWN transcript
          // (childComplete) or the parent's terminal `task` part (completedChildIds) — or, as a last
          // resort, once it has been structurally at rest past LAST_RESORT_MS. Until then it's
          // deferred (recorded in `children` so its own events skip top-level; no partial write).
          // Once flushed it isn't re-fetched, so the per-idle re-fetch of a pending child is bounded.
          async function flushSubagents(parent: string, parentMsgs: any[]) {
            try {
              const done = completedChildIds(parentMsgs)
              const res: any = await client.session.children({ path: { id: parent } })
              const kids: any[] = Array.isArray(res) ? res : (res?.data ?? [])

              // Bound childFirstSeen: drop last-resort timers for children no longer returned by the
              // scan. A transient drop only RESETS a timer on reappearance (longer defer) — never an
              // early flush — so this is safe and keeps the map from growing across a long session.
              const currentIds = new Set<string>(kids.map((k: any) => k?.id).filter(Boolean))
              for (const id of childFirstSeen.keys()) if (!currentIds.has(id)) childFirstSeen.delete(id)

              for (const k of kids) {
                const cid = k?.id
                if (!cid) continue
                children.add(cid)
                if (flushedChildren.has(cid)) continue // already written — no re-fetch

                const cmsgs = await fetchMessages(cid)
                if (cmsgs.length === 0) continue // fetch failed/empty — retry next idle (no state change)

                let ready = done.has(cid) || childComplete(cmsgs)
                if (!ready && structurallyAtRest(cmsgs)) {
                  // Structurally done but missing every end-of-turn marker. Flush only once the
                  // transcript has been UNCHANGED for the whole window: a changed key (new part, a
                  // tool turning terminal, or growing text) resets the timer, so a child still
                  // streaming markerless text is never flushed mid-stream.
                  const k = stabilityKey(cmsgs)
                  const prev = childFirstSeen.get(cid)
                  if (!prev || prev.key !== k) childFirstSeen.set(cid, { key: k, since: Date.now() })
                  else ready = (Date.now() - prev.since) >= LAST_RESORT_MS
                }
                if (!ready) continue // not complete yet — defer (no partial write)

                if (writeMessages(childFile(parent, cid), cmsgs)) {
                  flushedChildren.add(cid) // mark flushed only on a successful write
                  childFirstSeen.delete(cid)
                }
              }
            } catch {
              // never disrupt the OpenCode session
            }
          }

          return {
            // Team-memory injection. OpenCode calls this once per LLM REQUEST with a mutable
            // { system: string[] } that it rebuilds from scratch each time, so appending on every
            // request is what keeps the index in the model's context for the whole session — and each
            // array still ends up with exactly one copy.
            //
            // Four things this must not do, each measured against opencode 1.18.9:
            //  1. Never inject without a sessionID. The same hook name is also triggered by OpenCode's
            //     agent-config GENERATOR, which passes no sessionID — injecting there would pollute
            //     generated agent definitions.
            //  2. Never inject into a subagent's session. `children` is the classifier's own record;
            //     an id it has not proven top-level simply has no cached fragment.
            //  3. Never REPLACE or reorder existing entries. system[0] is OpenCode's whole assembled
            //     prompt; it also collapses entries 1..n itself, but only while system[0] is
            //     unchanged, so mutating it would defeat OpenCode's own normalisation.
            //  4. Never throw. OpenCode awaits this hook without a try/catch, so an exception here
            //     would surface as a failed model request.
            "experimental.chat.system.transform": async (input: any, output: any) => {
              try {
                const sid = input?.sessionID
                if (!sid) return                       // (1) the agent-config generator path
                if (children.has(sid)) return          // (2)
                const system: any = output?.system
                if (!Array.isArray(system)) return

                let fragment = memory.get(sid)

                if (fragment === undefined) {
                  // The classify+start for a brand-new session runs CONCURRENTLY with its first
                  // request, so without this wait the very first turn — often the only turn — would
                  // miss the fragment its start is already fetching.
                  const pending = pendingStart.get(sid)
                  if (pending) {
                    await Promise.race([
                      pending,
                      new Promise((res) => setTimeout(res, MEMORY_WAIT_MS)),
                    ])
                    fragment = memory.get(sid)
                  } else if (!started.has(sid)) {
                    // Nothing cached and nothing in flight: the plugin never saw this session start
                    // (loaded mid-session, or a resumed one). Heal in the BACKGROUND — a kcap spawn
                    // belongs nowhere near the critical path of a model request — and inject from the
                    // next request on. ensureStarted's classify fails closed, so ambiguous parentage
                    // defers rather than injecting into a possible child.
                    //
                    // Bounded, because a session that never classifies would otherwise re-probe on
                    // every single request for the life of the process.
                    const attempts = coldStarts.get(sid) ?? 0
                    if (attempts < MEMORY_COLD_START_ATTEMPTS) {
                      coldStarts.set(sid, attempts + 1)
                      void ensureStarted(sid)
                    }
                  }
                }

                if (!fragment) return
                // (3) Append only, and only once per array — the marker check is what keeps this
                // correct if a future OpenCode retains transformed entries instead of rebuilding.
                if (system.some((s: any) => typeof s === "string" && s.includes(MEMORY_MARKER))) return
                system.push(fragment)
              } catch {
                // (4) fail open: leave the system prompt exactly as it was
              }
            },
            event: async ({ event }: any) => {
              try {
                const type = event?.type
                if (type === "session.updated") {
                  const info = event?.properties?.info
                  const id = info?.id
                  const title = info?.title
                  if (id && info?.parentID) { children.add(id); return }
                  if (!id || children.has(id) || typeof title !== "string" || /^New session - \d{4}-/.test(title)) return
                  if (lastTitle.get(id) === title) return
                  mkdirSync(dir, { recursive: true })
                  // time only when OpenCode supplied one: an invented time would outrank a later Regenerate.
                  const line: any = { type: "session_title", title }
                  if (typeof info?.time?.updated === "number") line.time = info.time.updated
                  appendFileSync(file(id), JSON.stringify(line) + "\n")
                  // Only after the append succeeds, so a failed write is retried by the next update.
                  rememberTitle(id, title)
                  return
                }
                if (type === "session.deleted") {
                  // Unlike other events, session.deleted carries properties.info (a Session), not
                  // properties.sessionID — fall back so this never skips cleanup below.
                  const id = event?.properties?.info?.id ?? event?.properties?.sessionID
                  if (!id) return
                  // Drop this session's cached fragment promptly rather than waiting for the bounded
                  // map to evict it. The bound is the guarantee; this is the tidy path.
                  memory.delete(id)
                  coldStarts.delete(id)
                  lastTitle.delete(id)
                  return
                }
                const sid = event?.properties?.sessionID
                if (!sid) return
                if (children.has(sid)) return  // known subagent — its parent streams it
                if (type === "session.created") {
                  // START a top-level session only on a CONFIRMED classification — never on
                  // "unknown" (a session.get hiccup), which would misfile a child as both a
                  // top-level session and a subagent. "unknown" defers to the next idle.
                  // Via ensureStarted so the in-flight marker exists from this call's first
                  // synchronous instant — the first LLM request races this.
                  await ensureStarted(sid, event.properties?.info)
                } else if (type === "session.idle") {
                  if (!started.has(sid)) {
                    // child → skip; unknown → retry next idle
                    if (!(await ensureStarted(sid))) return
                  }
                  // Fetch the parent transcript ONCE and reuse it for both the write and the
                  // subagent completion-scan (avoids two full fetches per idle / snapshot skew).
                  const msgs = await fetchMessages(sid)
                  writeMessages(file(sid), msgs)
                  await flushSubagents(sid, msgs)
                }
              } catch {
                // never disrupt the OpenCode session
              }
            },
            // OpenCode tells an MCP server nothing about the session calling it, so a kcap call that
            // names none is stamped with the caller's. The args object is the one OpenCode sends on, so
            // it is mutated in place, never replaced. Only a session proven top-level is stamped: a
            // subagent's id names no session the server stores, and one still being classified may be one.
            "tool.execute.before": async (input: any, output: any) => {
              try {
                const sid = input?.sessionID
                const args = output?.args
                if (!sid || !CALLER_SESSION_TOOLS.has(input?.tool)) return
                if (!args || typeof args !== "object") return
                if (args.session_id !== undefined && args.session_id !== null && args.session_id !== "") return
                if (!started.has(sid)) {
                  const pending = pendingStart.get(sid)
                  if (pending) await Promise.race([pending, new Promise((res) => setTimeout(res, MEMORY_WAIT_MS))])
                }
                if (!started.has(sid) || children.has(sid)) return
                args.session_id = sid
              } catch {
                // never disrupt the OpenCode session
              }
            },
          }
        }

        // ── OpenCode v2 ──────────────────────────────────────────────────────────────────────────────
        // v2 runs plugins in its server process, often the long-lived background service, and may set
        // up one instance per location there, so session state is module-wide. A session's file gets its
        // title lines and each user, assistant and shell message once it settles, as the session's context
        // returns it; a subagent's goes beside its parent's, as on v1.

        const v2 = {
          started: new Map<string, true>(),
          children: new Map<string, true>(),
          memory: new Map<string, string>(),
          pendingStart: new Map<string, Promise<boolean>>(),
          retryAt: new Map<string, number>(),
          waitExpired: new Map<string, true>(),
          pendingTitle: new Map<string, { title: string; time?: number }>(),
          lastTitle: new Map<string, string>(),
          beatAt: new Map<string, number>(),
          restartAt: new Map<string, number>(),
          tools: new Map<string, Set<string>>(),
          parentOf: new Map<string, string>(),
          written: new Map<string, Set<string>>(),
          capturing: new Map<string, Promise<void>>(),
        }
        const V2_RECORDED = new Set(["user", "assistant", "shell"])
        const V2_CAPTURE_EVENTS = new Set([
          "session.step.ended", "session.step.failed", "session.shell.ended",
          "session.execution.succeeded", "session.execution.failed", "session.execution.interrupted",
        ])

        // When a message settled: a user message on arrival, an assistant or shell message once completed.
        function v2SettledAt(m: any): number | undefined {
          const at = m?.type === "user" ? m?.time?.created : m?.time?.completed
          return typeof at === "number" ? at : undefined
        }

        // A message is appended again only once more of it has settled: another part, or a tool reaching a
        // terminal state. kcap's event ids come from the message, so the repeat adds only what is new.
        function v2Key(m: any): string {
          const content: any[] = Array.isArray(m?.content) ? m.content : []
          let settledTools = 0
          for (const p of content) {
            const st = p?.state?.status
            if (p?.type === "tool" && (st === "completed" || st === "error")) settledTools++
          }
          return m.id + ":" + content.length + ":" + settledTools
        }
        const V2_MAX_SESSIONS = 64
        // Ids only, so a wider bound; an evicted session is classified, and at worst started, again.
        const V2_MAX_IDS = 1024
        const V2_RETRY_MS = 5000
        const V2_WAIT_MS = 10000
        // Well inside kcap's shortest idle window (KCAP_OPENCODE_IDLE_MINUTES is whole minutes).
        const V2_BEAT_MS = 5000
        const V2_TOOL_BEAT_MS = 30000

        // Bounded: most sessions end without a session.deleted, and the server process outlives them.
        // Returns the id it evicted, if any.
        function v2Remember<V>(map: Map<string, V>, key: string, value: V, max = V2_MAX_SESSIONS): string | undefined {
          map.delete(key)
          let evicted: string | undefined
          if (map.size >= max) {
            const oldest = map.keys().next()
            if (!oldest.done) { evicted = oldest.value; map.delete(evicted) }
          }
          map.set(key, value)
          return evicted
        }

        // A caller waits for an in-flight start at most once per session: a start still running after
        // one full wait is not waited on again, or every request would stall behind a hung kcap.
        async function v2Wait(sid: string, pending: Promise<unknown>) {
          if (v2.waitExpired.has(sid)) return
          let expired = false
          await Promise.race([pending, new Promise((res) => setTimeout(() => { expired = true; res(null) }, V2_WAIT_MS))])
          if (expired && v2.pendingStart.get(sid) === pending) v2Remember(v2.waitExpired, sid, true, V2_MAX_IDS)
        }

        // Unbounded on purpose: the start stays in flight until kcap settles, so a late fragment is still
        // cached, a late failure is still retried, and no second start overlaps a running one.
        async function v2RunKcap(shell: any, args: string[]): Promise<{ failed: boolean; out: string }> {
          try {
            const res: any = await shell`kcap ${args}`.quiet().nothrow()
            const out = res?.stdout
            return { failed: res?.exitCode !== 0, out: typeof out === "string" ? out : out ? out.toString() : "" }
          } catch {
            return { failed: true, out: "" }
          }
        }

        async function v2Setup(ctx: any) {
          if (api === "v1" || !ctx?.session?.hook || !ctx?.tool?.hook || !ctx?.event?.subscribe) return
          const shell = (globalThis as any).Bun?.$
          if (!shell) return
          api = "v2"

          const dir = join(homedir(), ".cache", "kcap", "opencode")
          const file = (sid: string) => join(dir, sid + ".jsonl")
          const childFile = (parent: string, child: string) => join(dir, parent, child + ".jsonl")
          // Messages that settled before this server loaded the plugin are history: kcap import reads them, and a
          // session copied from v1 carries its v1 messages again under ids v1 never gave them.
          const loadedAt = Date.now()

          // A server shared across sessions (the background service, `opencode serve`) outlives every one of them,
          // so its sessions have no end signal: the heartbeat beside the session's file says so, and kcap ends the
          // session once it goes quiet, leaving the end marker. `--standalone` runs a private server over stdio,
          // which exits with the run and ends the session that way.
          const shared = !process.argv.includes("--stdio")
          const heartbeat = (sid: string) => join(dir, sid + ".heartbeat")
          const ended = (sid: string) => join(dir, sid + ".ended")

          // The format kcap reads, written temp-then-rename so it never reads half a timestamp.
          function writeHeartbeat(sid: string) {
            const tmp = heartbeat(sid) + "." + process.pid + ".tmp"
            writeFileSync(tmp, new Date().toISOString())
            renameSync(tmp, heartbeat(sid))
            v2Remember(v2.beatAt, sid, Date.now(), V2_MAX_IDS)
          }

          // The end marker stays until a recorder for the session is running again, so a start that found the old
          // watcher still finishing is retried; every event checks it, and the session is marked unstarted at most
          // once per V2_RETRY_MS so that event's ensureStarted starts it again. Never during a start, which marked the
          // session started before it began and would not mark it again. The heartbeat write is throttled.
          function beat(sid: string, force = false) {
            if (!shared || !v2.started.has(sid)) return
            try {
              if (!v2.pendingStart.has(sid) && existsSync(ended(sid)) && (v2.restartAt.get(sid) ?? 0) <= Date.now()) {
                v2Remember(v2.restartAt, sid, Date.now() + V2_RETRY_MS, V2_MAX_IDS)
                v2.started.delete(sid)
              }
              const last = v2.beatAt.get(sid)
              if (!force && last !== undefined && Date.now() - last < V2_BEAT_MS) return
              writeHeartbeat(sid)
            } catch {}
          }

          // A long tool sends no events while it runs, so its session's heartbeat is kept fresh until it settles.
          let toolTimer: any
          function trackTools(type: string, sid: string, callId: unknown) {
            if (type === "session.tool.called" && typeof callId === "string") {
              const calls = v2.tools.get(sid) ?? new Set<string>()
              calls.add(callId)
              v2Remember(v2.tools, sid, calls)
            } else if ((type === "session.tool.success" || type === "session.tool.failed") && typeof callId === "string") {
              const calls = v2.tools.get(sid)
              calls?.delete(callId)
              if (calls?.size === 0) v2.tools.delete(sid)
            } else if (type === "session.deleted" || (type.startsWith("session.execution.") && type !== "session.execution.started")) {
              v2.tools.delete(sid)
            }
            if (v2.tools.size > 0 && !toolTimer) {
              toolTimer = setInterval(() => { for (const id of v2.tools.keys()) beat(id, true) }, V2_TOOL_BEAT_MS)
              toolTimer.unref?.()
            } else if (v2.tools.size === 0 && toolTimer) {
              clearInterval(toolTimer)
              toolTimer = undefined
            }
          }

          // Fails closed like v1: only a session the server reports without a parent is top-level. A
          // failed lookup is retried by a later event, at most once per V2_RETRY_MS. The in-flight start
          // is checked first, so a caller waits for the lifecycle post rather than seeing it as done.
          function ensureStarted(sid: string, cwd?: string): Promise<boolean> {
            const existing = v2.pendingStart.get(sid)
            if (existing) return existing
            if (v2.started.has(sid)) return Promise.resolve(true)
            if (v2.children.has(sid)) return Promise.resolve(false)
            if ((v2.retryAt.get(sid) ?? 0) > Date.now()) return Promise.resolve(false)

            const gate = (async () => {
              let info: any
              try { info = await ctx.session.get({ sessionID: sid }) } catch {}
              if (!info?.id) { v2Remember(v2.retryAt, sid, Date.now() + V2_RETRY_MS, V2_MAX_IDS); return false }
              v2.retryAt.delete(sid)
              if (info.parentID) {
                v2Remember(v2.children, sid, true, V2_MAX_IDS)
                v2Remember(v2.parentOf, sid, String(info.parentID), V2_MAX_IDS)
                return false
              }
              v2Remember(v2.started, sid, true, V2_MAX_IDS)
              try { mkdirSync(dir, { recursive: true }); appendFileSync(file(sid), "") } catch {}
              // Before kcap starts the watcher, which reads it to learn the session has no end signal. A standalone
              // run removes one a shared server left, or the session could end on idle while the run is open.
              try {
                if (shared) writeHeartbeat(sid)
                else {
                  rmSync(heartbeat(sid), { force: true })
                  rmSync(ended(sid), { force: true })
                }
              } catch {}
              const args = ["hook", "--opencode", "--event", "session-start", "--session", sid,
                            "--file", file(sid), "--memory-contract", "1"]
              const where = info?.location?.directory ?? cwd ?? ctx.location?.directory
              if (where) args.push("--cwd", String(where))
              if (ctx.app?.version) args.push("--version", String(ctx.app.version))
              const result = await v2RunKcap(shell, args)
              if (result.failed) {
                // Retried by a later event, like a failed lookup: the session must not read as recorded.
                v2.started.delete(sid)
                v2Remember(v2.retryAt, sid, Date.now() + V2_RETRY_MS, V2_MAX_IDS)
                return false
              }
              const fragment = result.out.trim()
              if (fragment.startsWith(MEMORY_MARKER) && !v2.memory.has(sid)) {
                // A session whose fragment is evicted is started again on its next request, and kcap
                // serves the fragment to each start of the same session.
                const evicted = v2Remember(v2.memory, sid, fragment)
                if (evicted) v2.started.delete(evicted)
              }
              flushTitle(sid)
              // What settled while the start ran, the session's own and its subagents', whose events found it unstarted.
              enqueueCapture(sid, file(sid))
              for (const [child, parent] of v2.parentOf) if (parent === sid) captureChild(child)
              return true
            })()

            v2.pendingStart.set(sid, gate)
            const clear = () => { v2.pendingStart.delete(sid); v2.waitExpired.delete(sid) }
            gate.then(clear, clear)
            return gate
          }

          // Appends what settled since the last read. Reads of one file run in turn, so a message is never
          // written twice by two events racing; one is marked written only once its append succeeded.
          async function capture(sid: string, target: string) {
            let res: any
            try { res = await ctx.session.context({ sessionID: sid }) } catch { return }
            const msgs: any[] = Array.isArray(res) ? res : (res?.data ?? [])
            const seen = v2.written.get(target) ?? new Set<string>()
            const pending: { key: string; line: string }[] = []
            for (const m of msgs) {
              if (!m?.id || !V2_RECORDED.has(m?.type)) continue
              const at = v2SettledAt(m)
              if (at === undefined || at < loadedAt) continue
              const key = v2Key(m)
              if (seen.has(key)) continue
              pending.push({ key, line: JSON.stringify(m) })
            }
            if (pending.length === 0) return
            try {
              mkdirSync(dirname(target), { recursive: true })
              appendFileSync(target, pending.map((p) => p.line).join("\n") + "\n")
            } catch {
              return
            }
            for (const p of pending) seen.add(p.key)
            v2Remember(v2.written, target, seen)
          }

          function enqueueCapture(sid: string, target: string) {
            const next = (v2.capturing.get(target) ?? Promise.resolve()).then(() => capture(sid, target)).catch(() => {})
            v2Remember(v2.capturing, target, next)
            next.then(() => { if (v2.capturing.get(target) === next) v2.capturing.delete(target) })
          }

          // A subagent of a recorded session goes beside its parent's file; a deeper one is not recorded, as on v1.
          function captureChild(sid: string) {
            const parent = v2.parentOf.get(sid)
            if (parent && v2.started.has(parent)) enqueueCapture(sid, childFile(parent, sid))
          }

          async function onEvent(ev: any) {
            const type = ev?.type
            const data = ev?.data
            const sid = data?.sessionID
            if (typeof type !== "string" || !sid) return
            if (type === "session.deleted") {
              v2.memory.delete(sid)
              v2.started.delete(sid)
              v2.children.delete(sid)
              v2.retryAt.delete(sid)
              v2.pendingTitle.delete(sid)
              v2.lastTitle.delete(sid)
              v2.beatAt.delete(sid)
              v2.restartAt.delete(sid)
              v2.parentOf.delete(sid)
              trackTools(type, sid, undefined)
              return
            }
            if (type === "session.created" && data?.parentID) {
              v2Remember(v2.children, sid, true, V2_MAX_IDS)
              v2Remember(v2.parentOf, sid, String(data.parentID), V2_MAX_IDS)
              return
            }
            if (v2.children.has(sid)) {
              if (V2_CAPTURE_EVENTS.has(type)) captureChild(sid)
              return
            }
            trackTools(type, sid, data?.id)
            beat(sid)
            if (type === "session.renamed" && typeof data?.title === "string") {
              // Held until the session is proven top-level, which a failed start can delay past this event.
              v2Remember(v2.pendingTitle, sid, { title: data.title, time: ev?.created })
            }
            // Bounded like every other wait: a start still running leaves the title for a later event.
            const gate = ensureStarted(sid, ev?.location?.directory)
            await v2Wait(sid, gate)
            if (v2.children.has(sid)) {
              if (V2_CAPTURE_EVENTS.has(type)) captureChild(sid)
              return
            }
            if (!v2.started.has(sid) || v2.pendingStart.get(sid) === gate) return
            flushTitle(sid)
            if (V2_CAPTURE_EVENTS.has(type)) enqueueCapture(sid, file(sid))
          }

          // Called by the event that brought the title and by the start that proves the session, so a
          // title outlives a start slower than any one event's wait.
          function flushTitle(sid: string) {
            const pending = v2.pendingTitle.get(sid)
            if (!pending) return
            v2.pendingTitle.delete(sid)
            const { title, time } = pending
            if (/^New session - \d{4}-/.test(title) || v2.lastTitle.get(sid) === title) return
            const line: any = { type: "session_title", title }
            if (typeof time === "number") line.time = time
            try {
              appendFileSync(file(sid), JSON.stringify(line) + "\n")
            } catch {
              if (!v2.pendingTitle.has(sid)) v2Remember(v2.pendingTitle, sid, pending)
              return
            }
            v2Remember(v2.lastTitle, sid, title)
          }

          // v2's replacement for the system-prompt transform; it runs before every agent model request
          // and rebuilds `system` each time, so one push per request keeps the index in context.
          await ctx.session.hook("context", async (req: any) => {
            try {
              const sid = req?.sessionID
              const system = req?.system
              if (!sid || v2.children.has(sid) || !Array.isArray(system)) return
              if (!v2.memory.has(sid)) await v2Wait(sid, ensureStarted(sid))
              const fragment = v2.memory.get(sid)
              if (!fragment || v2.children.has(sid)) return
              if (system.some((p: any) => typeof p?.text === "string" && p.text.includes(MEMORY_MARKER))) return
              system.push({ type: "text", text: fragment })
            } catch {
              // fail open: leave the request exactly as it was
            }
          })

          // A throw here would block the tool call, so nothing escapes.
          await ctx.tool.hook("execute.before", async (call: any) => {
            try {
              const sid = call?.sessionID
              const input = call?.input
              if (!sid || !CALLER_SESSION_TOOLS.has(call?.tool)) return
              if (!input || typeof input !== "object") return
              if (input.session_id !== undefined && input.session_id !== null && input.session_id !== "") return
              const pending = v2.pendingStart.get(sid)
              if (pending) await v2Wait(sid, pending)
              if (!v2.started.has(sid) || v2.children.has(sid)) return
              input.session_id = sid
            } catch {
              // never disrupt the OpenCode session
            }
          })

          const abort = new AbortController()
          void (async () => {
            try {
              for await (const ev of ctx.event.subscribe({ signal: abort.signal })) {
                onEvent(ev).catch(() => {})
              }
            } catch {
              // the subscription ends with the plugin
            }
          })()
          return () => {
            abort.abort()
            if (toolTimer) clearInterval(toolTimer)
          }
        }

        export default { id: "kcap", server: KcapPlugin, setup: v2Setup }
        """;

    public static bool IsInstalled(string pluginPath) => OwnedFile.IsInstalled(pluginPath, MarkerFileName);

    public static string? ReadMarker(string pluginPath) => InstallMarker.Read(pluginPath, MarkerFileName);

    public static void WriteMarker(string pluginPath) => InstallMarker.Write(pluginPath, MarkerFileName);

    public static void DeleteMarker(string pluginPath) => InstallMarker.Delete(pluginPath, MarkerFileName);

    /// <summary>Leaves a current file and marker untouched and says so.</summary>
    public static SettingsEdit Apply(string pluginPath) =>
        OwnedFile.Write(pluginPath, ExtensionContent, ReadMarker(pluginPath), WriteMarker);

    public static bool Install(string pluginPath) => Apply(pluginPath) is SettingsEdit.Changed or SettingsEdit.Unchanged;

    /// <summary>Removes kcap.ts + marker. Returns true if kcap.ts existed.</summary>
    public static bool Remove(string pluginPath) {
        var existed = File.Exists(pluginPath);
        try {
            if (existed) File.Delete(pluginPath);
            DeleteMarker(pluginPath);
        } catch {
            return false;
        }
        return existed;
    }
}
