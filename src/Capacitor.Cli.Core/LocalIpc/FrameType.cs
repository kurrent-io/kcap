namespace Capacitor.Cli.Core.LocalIpc;

/// Wire contract for the daemon↔local-client socket. Values are explicit and
/// MUST be append-only — they are serialized as a single byte (see FrameCodec).
public enum FrameType : byte {
    // client → daemon
    Spawn   = 1,
    Attach  = 2,
    Stdin   = 3,
    Resize  = 4,
    Detach  = 5,
    List    = 6,   // request the daemon's agent list (for `kcap agent ls`); Text = "title" asks for the title column
    Restart = 7,   // request restart-after-update (Text = "when-idle"|"now"|"force"|"turn-boundary")
    Stop    = 8,   // stop an agent (Text = agent id; empty = every agent this daemon hosts)
    StopV2  = 10,  // stop with a force flag (see FrameCodec.StopV2); supersedes Stop
    Hello   = 15,  // optional one-shot: client info (Text = ClientHelloDto JSON; empty valid)
    StatusSubscribe = 16, // long-lived: push DaemonStatus snapshots (immediate + on change)
    // v2 consent frames (append-only). A v1 daemon's codec throws on these bytes
    // before routing — that codec-level rejection IS the down-level fail-closed contract.
    ConsentSubscribeV2 = 17, // long-lived: v2 subscribe (same reply stream as ConsentSubscribe)
    ConsentResolveV2   = 18, // one-shot: resolve requiring the prompt_id identity echo
    ConsentRulesPutV2  = 19, // one-shot: replace the policy, gated on an ExpectedName/ExpectedServerUrl echo (ack is ConsentAck)
    // Consent control frames — values append-only
    ConsentSubscribe = 11, // long-lived: replay pending + push new ConsentPending frames
    ConsentResolve   = 12, // one-shot: resolve a pending request (Text = ConsentResolveDto JSON)
    ConsentRulesGet  = 13, // request the current ConsentPolicyDto
    ConsentRulesPut  = 14, // replace the policy (Text = ConsentPolicyDto JSON)
    // Permission control frames — values append-only
    PermissionSubscribe = 20, // long-lived: replay pending + push PermissionPending/PermissionResolved
    PermissionResolve   = 21, // one-shot: settle a pending request (Text = PermissionResolveDto JSON)
    // Composer input for a hosted agent — one-shot; the ack lands when the daemon's delivery settles.
    SendText = 22, // Text = SendTextDto JSON
    // Daemon settings — one-shot; the ack carries the value in effect.
    DaemonSettingsPut = 23, // Text = DaemonSettingsPutDto JSON
    // Composer input with attachments — one-shot; acked on SendTextAck when the delivery settles.
    SendTextWithAttachments = 24, // Text = SendTextWithAttachmentsDto JSON
    // Rename fence — long-lived: acquire holds the fence for the connection's life; commit and abort
    // follow on the same connection. Every reply is AdmissionFenceAck.
    AdmissionFenceAcquire = 25, // Text = AdmissionFenceAcquireDto JSON
    AdmissionFenceCommit  = 26,
    AdmissionFenceAbort   = 27,
    // Daemon shutdown and interrupted-agent retry — one-shot; each is acked once.
    Shutdown    = 28, // Text = ShutdownRequestDto JSON
    AgentResume = 29, // Text = agent id
    // Attach, answered with RuntimeStarted ahead of the Attached/AttachedReadOnly reply. Sent only to a
    // daemon advertising AgentAttachClient.RuntimeCapability.
    AttachWithRuntime = 30, // Text = agent id
    // The session a hosted agent is bound to — one-shot. Sent only to a daemon advertising
    // AgentSessionIpc.Capability.
    AgentSession = 31, // Text = agent id
    AccountsSubscribe = 32, // long-lived: push an AccountsSnapshot (immediate + on change)
    // Session rename — one-shot; acked on SessionRenameAck.
    SessionRename = 33, // Text = SessionRenameDto JSON
    // Hand-off probe — one-shot; answered on HandoffProbeReply.
    HandoffProbe = 34, // Text = HandoffProbeRequestDto JSON
    // A hand-off's takeover outcome — one-shot; answered on HandoffOutcomeReply.
    HandoffOutcomeQuery = 35, // Text = the successor's session id
    // In-place resume probe — one-shot; answered on ResumeProbeReply.
    ResumeProbe = 36, // Text = ResumeProbeRequestDto JSON
    // Recording — one-shot. RecordSource goes only to a daemon advertising RecordingIpc.Capability.
    RecordSource = 37, // Text = RecordSourceDto JSON; answered on RecordSourceAck
    // A daemon from before terminal sessions reads FinishSource's whole text as the key, so only a terminal claim's finish adds the process.
    FinishSource = 38, // Text = the source's key, then for a terminal claim the asking hook's process id and start token, a line each; answered on FinishSourceAck
    DisableSession = 39, // Text = the session's id; goes only to a daemon advertising RecordingIpc.DisableCapability; answered on DisableSessionAck
    RecordTerminalSource = 40, // Text = RecordTerminalSourceDto JSON; goes only to a daemon advertising RecordingIpc.TerminalCapability; answered on RecordSourceAck
    SteeringSet = 41, // Text = SteeringIpc.On | SteeringIpc.Off; goes only to a daemon advertising SteeringIpc.SwitchCapability; answered on SteeringSetAck
    AgentCommands = 42, // Text = agent id; goes only to a daemon advertising AgentCommandsIpc.Capability; answered on AgentCommandsReply
    CompactAgent = 43, // Text = agent id; goes only to a daemon advertising InputWire.CompactCapability; answered on SendTextAck
    CommandsQuery = 44, // Text = CommandsQueryDto JSON; goes only to a daemon advertising AgentLookupIpc.Capability; answered on CommandsQueryReply
    FilesQuery = 45, // Text = FilesQueryDto JSON; goes only to a daemon advertising AgentLookupIpc.Capability; answered on FilesQueryReply
    SignInConsent = 46, // Text = agent id, sent when the user chose to sign a lapsed Claude back in; goes only to a daemon advertising SignInIpc.Capability; answered on SignInConsentAck
    LiveReplyWatch = 47, // long-lived: Text = agent id; goes only to a daemon advertising LiveReply.Capability; answered with LiveReply frames
    // daemon → client
    Attached  = 64,
    Stdout    = 65,
    Exited    = 66,
    Error     = 67,
    AgentList = 68, // UTF-8 table payload: one `id\tstatus\trepo\tkind\tflowRunId\tflowRole[\ttitle[\tstate]]` line per agent
    RestartAck = 69, // acknowledgement for Restart (Text = short status)
    StopAck    = 70, // Text = one `id\tstatus` line per agent: "stopped", "skipped", "failed", or "missing".
                    // StopV2 reports "missing" only when neither a live agent nor a PID record exists.
    AttachedReadOnly = 71, // Attached for a protected agent: id + reason + snapshot, no input accepted
    HelloReply = 75, // Text = HelloReplyDto JSON: protocol/daemon version, name, capabilities
    DaemonStatus = 76, // Text = DaemonStatusDto JSON: daemon block + full agent list snapshot
    // Consent control frames — values append-only
    ConsentPending = 72, // Text = ConsentPendingDto JSON, pushed on ConsentSubscribe
    ConsentRules   = 73, // Text = ConsentPolicyDto JSON, reply to ConsentRulesGet
    ConsentAck     = 74, // Text = ConsentAckDto JSON, reply to ConsentResolve/ConsentRulesPut
    PermissionPending  = 77, // Text = PermissionPendingDto JSON, pushed on PermissionSubscribe
    PermissionResolved = 78, // Text = PermissionResolvedDto JSON, pushed on every settlement
    PermissionAck      = 79, // Text = PermissionAckDto JSON, reply to PermissionResolve
    SendTextAck = 80, // Text = SendTextAckDto JSON, reply to SendText
    DaemonSettingsAck = 81, // Text = DaemonSettingsAckDto JSON, reply to DaemonSettingsPut
    AdmissionFenceAck = 82, // Text = AdmissionFenceAckDto JSON, reply to every fence frame
    ShutdownAck    = 83, // Text = "stopping"
    AgentResumeAck = 84, // Text = "resuming" | "not_interrupted" | "unknown"
    RuntimeStarted = 85, // BE64 UTC ticks: the attached runtime's start, as the resume ledger's started_at
    AgentSessionReply = 86, // Text = the agent's session id; empty when the daemon hosts no such agent or it has none yet
    AccountsSnapshot = 87, // Text = AccountsSnapshotDto JSON, pushed on AccountsSubscribe
    SessionRenameAck = 88, // Text = SessionRenameAckDto JSON, reply to SessionRename
    HandoffProbeReply = 89, // Text = HandoffProbeReplyDto JSON, reply to HandoffProbe
    HandoffOutcomeReply = 90, // Text = HandoffOutcomeReplyDto JSON, reply to HandoffOutcomeQuery
    ResumeProbeReply = 91, // Text = ResumeProbeReplyDto JSON, reply to ResumeProbe
    RecordSourceAck = 92, // Text = RecordingIpc.Recording | RecordingIpc.Refused
    FinishSourceAck = 93, // Text = RecordingIpc.Finished | RecordingIpc.NotHeld
    DisableSessionAck = 94, // Text = RecordingIpc.Stopped | RecordingIpc.SendInFlight | RecordingIpc.NotHeld
    SteeringSetAck = 95, // Text = SteeringSetAckDto JSON
    AgentCommandsReply = 96, // Text = JSON array of HostedAgentCommand; empty when the agent is unknown or reported none
    CommandsQueryReply = 97, // Text = CommandsQueryReplyDto JSON
    FilesQueryReply = 98, // Text = FileSearchResult JSON
    SignInConsentAck = 99, // Text = SignInIpc.Sent | SignInIpc.NotWaiting | SignInIpc.Unknown
    LiveReply = 100, // the agent's reply so far: [item id:LP][text], pushed on LiveReplyWatch
}
