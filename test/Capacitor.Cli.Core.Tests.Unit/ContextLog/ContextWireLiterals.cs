namespace Capacitor.Cli.Core.Tests.Unit.ContextLog;

/// <summary>Hand-written snake_case literals of the context wire records; copied byte for byte from the server fixture of the same name.</summary>
public static class ContextWireLiterals {
    public const string PinnedMinimalLaunchJson =
        """
        {"agent_id":"a1","prompt":"p","model":"m","effort":null,"repo_path":"/r","tools":null,"attachment_ids":null,"vendor":"claude","kind":"default","review":null,"base_ref":null,"mcp_allowlist":null,"borrowed":false,"borrow_cwd":null,"flow_run_id":null,"flow_role":null,"epoch":null,"seq":null,"command_id":null,"reviewer_certification":null,"codex_posture":null,"requester_user_id":null,"requester_is_owner":null,"inactivity_bound_seconds":null,"requester_display":null,"acp_permission_preset":null,"resume_session_id":null,"explicit_reviewer_model":null,"permission_mode":null,"title":null,"title_derived":false,"account_id":null,"expected_runtime_transport":null,"scratch_workspace":false}
        """;

    public const string ContextSeedReference    = """{"grant_id":"g1","tier":"native_inject"}""";
    public const string ContextSeedReadRequest  = """{"agent_id":"a1","grant_id":"g1","cursor":"17","max_items":200}""";
    public const string ContextSeedPage         = """{"items":[{"k":1}],"next_cursor":"18","through":"99","outcome":"ok"}""";
    public const string ContextLogFilter        = """{"authors":["p1"],"kinds":["agent_message"],"text":"needle"}""";
    public const string ContextLogReadRequest   = """{"agent_id":"a1","from":"10","to":"20","filter":{"authors":["p1"],"kinds":["agent_message"],"text":"needle"}}""";
    public const string ContextLogReadResponse  = """{"outcome":"ok","text":"hello","next_from":"21","through":"99","truncated":true}""";
    public const string SeedAgentHistoryCommand = """{"agent_id":"a1","seed":{"grant_id":"g1","tier":"native_inject"},"command_id":"c1"}""";
    public const string SeedAgentHistoryResponse = """{"outcome":"injected","injected_count":3,"reason":null}""";
    public const string DaemonConnectArgsWithVendorCapabilities =
        """{"name":"d","platform":"darwin","repo_paths":[],"max_agents":1,"live_agent_ids":null,"instance_id":null,"version":null,"supported_vendors":null,"machine_id":null,"live_agents":null,"unattended_vendors":null,"quarantined":null,"epoch":null,"highest_accepted_seq":null,"last_processed_seq":null,"startup_reap_complete":null,"resolved_startup_candidates":null,"unresolved_startup_candidates":null,"startup_discovery":null,"recordless_survivors_impossible":null,"supports_sequenced_commands":false,"highest_resolution_generation":null,"unattended_vendor_capabilities":null,"supports_correlated_status_reports":false,"pr_review_vendors":null,"acp_preset_vendors":null,"permission_mode_vendors":null,"eval_protocol_version":1,"vendor_models":null,"supports_raw_input":false,"supports_branch_base_ref":false,"resuming_agents":null,"active_count":null,"active_count_version":null,"acp_presets":null,"supports_account_launches":false,"accounts":null,"supports_abbreviated_sha_base_ref":false,"vendor_models_by_account":null,"headless_vendors":null,"supports_scratch_workspace":false,"supports_handoff_launch":false,"supports_resume_in_place":false,"supports_input_acks":false,"supports_deny_message":false,"capabilities":null,"hosted_vendor_capabilities":{"codex":["seed-inject/1","turn-attest/1"]}}""";
}
