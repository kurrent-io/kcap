# Harness adapter trajectory export

Implements the export-first proposal at https://kurrent.kcap.ai/pages/11e7af699c2142c0a4fea0d946702a39.

The CLI exports ATIF-v1.7 from the existing permission-checked session and stream APIs.
It follows count-based pagination, bounds each stream at its initial tail, correlates
tool results by call id, embeds recorded subagent streams, and preserves unknown
repository state as unknown. No new permission system or training infrastructure.

The command requires an explicit session id and a new output file. Secret redaction
is reapplied to decoded strings. A file of literal sensitive values can additionally
redact customer data. Read, conversion, or redaction failures must not publish a
partial output. Existing output files are never overwritten.

Canonical events are not guaranteed to represent one inference each. Export preserves
their boundaries and does not invent inference counts. Echoed usage is excluded.
Tool outputs attach to their call's step. Unknown non-conversation events are counted
in metadata. Multimodal attachment downloading is outside this first text exporter.

Each tool call may carry `extra.kcap.action` and each result `extra.kcap.status`.
These repeat facts the canonical event already stored: the tool kind, the shell
command, path text with a `posix`, `windows`, or `other` shape, a recorded working
directory, a recorded error flag, and a recorded exit code. A Windows path is split
into its drive and segments and is not rewritten to a POSIX prefix. The vendor's
function name, arguments, and result text are unchanged. A missing or null flag stays missing.
A stored error flag is also copied to `observation.results[].extra.is_error`. The
record is for any ATIF reader. It does not decide which commands are checks, and it
does not build a task image.

Repository metadata must come from recorded evidence. Codex session-start extensions
already carry the recorded commit and harness version. Never probe the current checkout
to fill historical start/end fields. Start/end dirty-state capture for other harnesses,
server retention of PR base/merge SHAs, and the corpus pilot remain separate deliverables
of the proposal. Training and environment building remain in the customer's ML stack.

Validation: regression tests for mapping, pagination and permission failures, nested
streams, redaction and atomic output; validate an emitted fixture using Harbor's own
Trajectory model; build and NativeAOT publish the CLI.
