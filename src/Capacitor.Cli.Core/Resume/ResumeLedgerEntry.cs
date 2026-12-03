using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

[assembly: SuppressMessage("Naming", "CA1716", Scope = "namespace", Target = "~N:Capacitor.Cli.Core.Resume", Justification = "Resume is the domain term; no consumer language needs it as a namespace keyword.")]

namespace Capacitor.Cli.Core.Resume;

public sealed record ResumeLedgerEntry(
    int SchemaVersion,
    string AgentId,
    string DaemonId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string Vendor,
    string Transport,
    string? SessionId,
    string? VendorSession,
    ResumeLaunchDescriptor Launch,
    ResumeState State,
    int Attempts,
    string? LastError,
    string? PredecessorInstanceId,
    DateTimeOffset? ResumingAt,
    string? DaemonInstanceId = null,
    // Agents this one continued, whose attachment directories its prompt still names; the boot sweep
    // keeps them for as long as this entry lives.
    IReadOnlyList<string>? InheritedAgentIds = null,
    // What a client needs to open the agent's terminal and transcript while it has no process: the
    // runtime's own answers, null in an entry written before the runtime started or by an older daemon.
    bool? HasTerminal = null,
    string? TranscriptFormat = null,
    // Null until the transcript is found, which for a discovered one is after the runtime starts.
    string? TranscriptPath = null,
    // A flow participant's resume shape; null for an interactive agent.
    ParticipantResume? Participant = null,
    // The daemon epochs this agent was launched under and now runs under: an end from a process of an
    // earlier run is not this run's end.
    string? RunEpoch = null,
    string? LaunchEpoch = null,
    // Set by whatever committed this run's session end; a stamped run is never resumed.
    DateTimeOffset? EndCommittedAt = null,
    string? EndCommittedEpoch = null,
    string? EndCommittedSession = null,
    // True when the committed end is a soft one, the watcher's idle timeout, which a later turn of the same session
    // shows the session outlived. Null or false for a real end, and in an entry from an older writer, which a turn never
    // clears.
    bool? EndCommittedSoft = null,
    // When the runtime now recorded started; each launch and each resume stamps its own, so a client can
    // tell the runtime it attached to from a successor. Null before the runtime starts.
    DateTimeOffset? StartedAt = null,
    // Whether the agent had nothing in flight (waiting for input, no live or unsettled subagent) when the entry was
    // last written; a running daemon keeps it current, so it is set while Running too. Null in an entry from an
    // older daemon, which reads as interrupted mid-turn.
    bool? AwaitingInput = null,
    // The session's kcap id, so a resume and a restarted daemon's row keep it. Null until the session is found, for a
    // session that takes its derived id, and in an entry from an older daemon.
    string? KcapSessionId = null,
    // The turn a keep stop cut, as the vendor names it, while its interrupt may not have reached the server; its
    // successor records the interruption once. Null when nothing was in flight, and after the resume.
    string? CutTurnId = null
) {
    public const int CurrentSchemaVersion = 1;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ResumeLedgerEntry))]
[JsonSerializable(typeof(ParticipantResume))]
public partial class ResumeLedgerJsonContext : JsonSerializerContext;
