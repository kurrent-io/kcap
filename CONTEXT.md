# Transcript tools

A session records the tools an agent invokes and the results its harness reports.

## Language

**Tool use**

One invocation in an agent's session, including its call and any result that can be matched to it. A tool use can remain unanswered.

**Tool call**

The harness's record of a request to invoke a tool. A call can request several changes or run a script containing several operations.

**Tool result**

The harness's response to a call. A response can report a failure, contain no output or leave the outcome unknown.

**Tool action**

The operation a call requests, such as reading a file or looking up a tool. A requested action alone cannot establish which effects occurred.

**Tool hint**

A possible action suggested by the contents of a command or script. It has no independent result.
