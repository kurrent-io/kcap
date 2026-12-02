using System.Text.Json;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

/// <summary><c>StreamAgentStateUpdates</c> frames in the engine's wire shape, each wrapped in <c>{"update": …}</c>.</summary>
internal static class EngineFrames {
    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static JsonElement Status(string status) =>
        Json($$$"""{"update":{"status":"CASCADE_RUN_STATUS_{{{status}}}"}}""");

    public static JsonElement Planner(uint index, string text, string status = "RUNNING") =>
        Steps(status, index, $$$"""{"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"response":"{{{text}}}"}}""");

    public static JsonElement Waiting(uint index, string action, string target) =>
        Steps("RUNNING", index,
            """{"type":"CORTEX_STEP_TYPE_GENERIC","status":"CORTEX_STEP_STATUS_WAITING","requestedInteraction":{"permission":{"resource":"""
          + $$"""{"action":"{{action}}","target":"{{target}}"}""" + "}}}");

    public static JsonElement CommandCall(uint index, string callId) =>
        Steps("RUNNING", index,
            $$$"""{"type":"CORTEX_STEP_TYPE_PLANNER_RESPONSE","status":"CORTEX_STEP_STATUS_DONE","plannerResponse":{"toolCalls":[{"id":"{{{callId}}}","name":"run_command","argumentsJson":"{}"}]}}""");

    public static JsonElement CommandResult(uint index, string callId, string status, string output) =>
        Steps("RUNNING", index,
            $$$$"""{"type":"CORTEX_STEP_TYPE_RUN_COMMAND","status":"CORTEX_STEP_STATUS_{{{{status}}}}","metadata":{"toolCall":{"id":"{{{{callId}}}}","name":"run_command"}},"runCommand":{"exitCode":0,"combinedOutput":{"full":"{{{{output}}}}"}}}""");

    public static JsonElement Canceled(uint index) =>
        Steps("RUNNING", index, """{"type":"CORTEX_STEP_TYPE_GENERIC","status":"CORTEX_STEP_STATUS_CANCELED"}""");

    static JsonElement Steps(string status, uint index, string step) =>
        Json($$$"""{"update":{"status":"CASCADE_RUN_STATUS_{{{status}}}","mainTrajectoryUpdate":{"stepsUpdate":{"indices":[{{{index}}}],"steps":[{{{step}}}]"""
          + "}}}}");
}
