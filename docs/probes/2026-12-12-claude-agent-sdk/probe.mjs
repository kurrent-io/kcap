// Runs one short Claude Agent SDK query against the locally signed-in Claude Code and records what
// crosses the wire. Usage: node probe.mjs <empty-scratch-dir>
//
// The SDK spawns the CLI itself, so spawnClaudeCodeProcess is the tap: it starts the real binary
// and logs every stdin/stdout line to wire.log, tagged by direction. messages.ndjson holds what the
// SDK yields to the host, and the transcript location is printed at the end for comparison.
import { spawn } from "node:child_process";
import { appendFileSync, existsSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { homedir } from "node:os";
import { join, resolve } from "node:path";
import { query } from "@anthropic-ai/claude-agent-sdk";

const here = new URL(".", import.meta.url).pathname;
const cwd = resolve(process.argv[2] ?? "");
if (!process.argv[2] || !existsSync(cwd)) throw new Error("pass an existing empty scratch directory");

const wireLog = join(here, "wire.log");
const messagesLog = join(here, "messages.ndjson");
writeFileSync(wireLog, "");
writeFileSync(messagesLog, "");

const claude = process.env.PROBE_CLAUDE ?? "claude";

function tap(stream, direction, started) {
  let buffered = "";
  stream.on("data", (chunk) => {
    buffered += chunk.toString("utf8");
    let nl;
    while ((nl = buffered.indexOf("\n")) >= 0) {
      const line = buffered.slice(0, nl);
      buffered = buffered.slice(nl + 1);
      appendFileSync(wireLog, `${JSON.stringify({ t: Date.now() - started, dir: direction, line })}\n`);
    }
  });
}

const spawnClaudeCodeProcess = (options) => {
  const started = Date.now();
  appendFileSync(wireLog, `${JSON.stringify({ t: 0, dir: "spawn", command: options.command, args: options.args, cwd: options.cwd, envKeys: Object.keys(options.env ?? {}).filter((k) => k.startsWith("ANTHROPIC") || k.startsWith("CLAUDE")) })}\n`);
  const child = spawn(options.command, options.args, {
    cwd: options.cwd,
    env: options.env,
    signal: options.signal,
    stdio: ["pipe", "pipe", "pipe"],
  });
  tap(child.stdout, "stdout", started);
  tap(child.stderr, "stderr", started);
  const write = child.stdin.write.bind(child.stdin);
  child.stdin.write = (data, ...rest) => {
    appendFileSync(wireLog, `${JSON.stringify({ t: Date.now() - started, dir: "stdin", chunk: String(data).slice(0, 2000) })}\n`);
    return write(data, ...rest);
  };
  return child;
};

const seenTools = [];
const canUseTool = async (toolName, input) => {
  seenTools.push({ toolName, input });
  appendFileSync(messagesLog, `${JSON.stringify({ host: "canUseTool", toolName, input })}\n`);
  // Only `echo` runs in this probe, so allowing it keeps the turn short and proves the callback fires.
  return { behavior: "allow", updatedInput: input };
};

// The default writes a file: `echo` is read-only and Claude Code allows it without asking, so it would
// never reach canUseTool.
const prompt = process.argv[3] ?? "Create a file named probe-output.txt containing probe-ok with the Bash tool (touch then echo), then reply with the single word: done";
let sessionId;
const counts = {};
for await (const message of query({
  prompt,
  options: {
    cwd,
    pathToClaudeCodeExecutable: claude,
    spawnClaudeCodeProcess,
    permissionMode: "default",
    canUseTool,
    maxTurns: 4,
    // Empty env overrides would hide the login; the probe deliberately inherits the shell env.
    env: { ...process.env },
  },
})) {
  counts[message.type] = (counts[message.type] ?? 0) + 1;
  if (message.session_id) sessionId ??= message.session_id;
  appendFileSync(messagesLog, `${JSON.stringify(message)}\n`);
}

// Claude Code keys its project folder by the working directory with every non-alphanumeric
// character replaced by "-".
const projectDir = join(homedir(), ".claude", "projects", cwd.replace(/[^a-zA-Z0-9]/g, "-"));
const transcripts = existsSync(projectDir)
  ? readdirSync(projectDir).filter((f) => f.endsWith(".jsonl")).map((f) => ({ f, m: statSync(join(projectDir, f)).mtimeMs })).sort((a, b) => b.m - a.m)
  : [];

console.log(JSON.stringify({ sessionId, messageTypes: counts, canUseToolCalls: seenTools.length, projectDir, transcripts: transcripts.map((t) => t.f) }, null, 2));
