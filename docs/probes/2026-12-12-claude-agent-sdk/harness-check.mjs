// Checks what the SDK's default options leave out of the Claude Code harness. Usage:
//   node harness-check.mjs <cwd> <variant>
// variant: default   — no systemPrompt, settingSources omitted (SDK defaults)
//          preset    — systemPrompt { type: 'preset', preset: 'claude_code' }
//          isolated  — settingSources: []
// cwd should hold a CLAUDE.md whose text the model is asked to repeat back.
import { query } from "@anthropic-ai/claude-agent-sdk";

const [cwd, variant = "default"] = process.argv.slice(2);
const options = { cwd, pathToClaudeCodeExecutable: "claude", maxTurns: 2, permissionMode: "default", canUseTool: async (_n, input) => ({ behavior: "allow", updatedInput: input }) };
if (variant === "preset") options.systemPrompt = { type: "preset", preset: "claude_code" };
if (variant === "isolated") options.settingSources = [];

const prompt = "If a CLAUDE.md file was loaded into your context, reply with the secret word it names. If none was loaded, reply exactly: none.";
let init, result;
for await (const message of query({ prompt, options })) {
  if (message.type === "system" && message.subtype === "init") init = message;
  if (message.type === "result") result = message;
}

console.log(JSON.stringify({
  variant,
  answer: result?.result,
  tools: init?.tools?.length,
  mcpServers: init?.mcp_servers?.map((s) => s.name),
  skills: init?.skills?.length,
  memoryPaths: init?.memory_paths,
  plugins: init?.plugins?.map((p) => p.name),
}, null, 2));
