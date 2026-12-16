# Transcript tools

A session records tool invocations and the outcomes the harness reports. See [Canonical tool use](docs/superpowers/specs/2026-12-15-canonical-tool-use-design.md) and [Local session history](docs/superpowers/specs/2026-12-15-local-session-history-design.md).

**Tool use** is the reader's view of one call, its progress and any matched result. It can remain unanswered.

**Tool call** is one request to invoke a tool. A single assistant event can contain multiple calls. Each retains its own ID and position in that event.

**Invocation** describes how the tool was called, including the mechanism, actor when known and references to the original inputs.

**Operation** is a requested action and its target. One call can request several operations, including multiple changes to the same file. The whole-call kind summarises the request for readers that do not inspect operations.

**Hint** is an unconfirmed possibility suggested by a command or script. It cannot establish execution or count as a requested operation.

**Skill availability** is a snapshot of versions present on disk, visible to the harness or offered on a specific turn. These are distinct observations.

**Skill load** records evidence of instruction delivery. An inferred file read stays distinguishable from a confirmed injection. Neither proves the agent followed the instructions.

**MCP server key** groups observed aliases only when a known binding establishes identity. The original spelling and its source remain available for inspection.

**Interrupt** is a request for approval or input. Its resolution records the decision. An approval alone cannot establish execution.

**Progress** is a nonterminal observation. It leaves the call open.

**Tool result** is a terminal response. Its outcome may be unknown and its output may be empty. Only confirmed effects belong in applied changes.

**Amendment** adds evidence to a specific recorded result while preserving the original observation.

**Source** identifies the recording session and agent that own an event. A later parent association changes its presentation without changing its identity.
