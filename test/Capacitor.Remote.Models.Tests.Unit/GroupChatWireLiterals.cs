namespace Capacitor.Remote.Models.Tests.Unit;

/// <summary>The server's pinned group chat JSON, copied verbatim from its test literals.</summary>
public static class GroupChatWireLiterals {
    public const string CreateRequest =
        """{"request_id":"11111111-1111-1111-1111-111111111111","host_agent_id":"agent-1","vendor":"claude","model":"opus","effort":"high","account_id":"acct-1"}""";

    public const string InviteRequest =
        """{"request_id":"11111111-1111-1111-1111-111111111111","vendor":"codex","model":"gpt-5","effort":"low","account_id":"acct-2"}""";

    public const string PostMessageRequest =
        """{"message_id":"22222222-2222-2222-2222-222222222222","text":"hello","attachment_ids":["a1","a2"]}""";

    public const string MakeMainRequest = """{"participant_id":"p1"}""";

    public const string WriteResponse =
        """{"group_id":"g1","participant_id":"p1","message_id":"22222222-2222-2222-2222-222222222222","turn_id":"33333333-3333-3333-3333-333333333333","steered":true}""";

    public const string RefusalError = """{"code":"group_closed","reason":"The group is closed."}""";

    public const string Detail =
        """{"group_id":"g1","host_session_id":"s-host","host_cutoff_event_number":41,"state":"open","main_participant_id":"p1","daemon_name":"box","participants":[{"participant_id":"p1","vendor":"claude","model":"opus","is_host":true,"is_main":true,"state":"live","agent_id":"agent-1","session_id":"s-host","earlier_session_ids":["s-old"],"introduced_session_id":null,"introduced_through":null},{"participant_id":"p2","vendor":"codex","model":"gpt-5","is_host":false,"is_main":false,"state":"invited","agent_id":null,"session_id":null,"earlier_session_ids":[],"introduced_session_id":"s-guest","introduced_through":6}],"turns":[{"turn_id":"00000000-0000-0000-0000-000000000001","participant_id":"p1","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a1","state":"waiting","reason":null,"requested_at":"2026-01-02T03:04:05+00:00","blocked_on":null},{"turn_id":"00000000-0000-0000-0000-000000000002","participant_id":"p1","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a2","state":"running","reason":null,"requested_at":"2026-01-02T03:04:05+00:00","blocked_on":"permission"},{"turn_id":"00000000-0000-0000-0000-000000000003","participant_id":"p2","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a3","state":"held","reason":null,"requested_at":"2026-01-02T03:04:05+00:00","blocked_on":null},{"turn_id":"00000000-0000-0000-0000-000000000004","participant_id":"p2","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a4","state":"unclear","reason":"inactivity","requested_at":"2026-01-02T03:04:05+00:00","blocked_on":null},{"turn_id":"00000000-0000-0000-0000-000000000005","participant_id":"p2","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a5","state":"failed","reason":"launch_failed","requested_at":"2026-01-02T03:04:05+00:00","blocked_on":null},{"turn_id":"00000000-0000-0000-0000-000000000006","participant_id":"p2","kind":"message","message_id":"00000000-0000-0000-0000-0000000000a6","state":"refused","reason":"gate_denied","requested_at":"2026-01-02T03:04:05+00:00","blocked_on":null}],"created_at":"2026-01-02T03:04:05+00:00","closed_at":null}""";

    /// <summary>A detail once the host session is deleted: the host's session and cutoff are withheld.</summary>
    public const string DetailWithoutHost =
        """{"group_id":"g1","host_session_id":null,"host_cutoff_event_number":null,"state":"open","main_participant_id":"p2","daemon_name":"box","participants":[],"turns":[],"created_at":"2026-01-02T03:04:05+00:00","closed_at":null}""";

    public const string EntryPage =
        """{"entries":[{"cursor":"123","kind":"message","at":"2026-01-02T03:04:05+00:00","author":{"kind":"agent","id":"p1","display":"Claude","vendor":"claude"},"message_id":"00000000-0000-0000-0000-0000000000a1","text":"hi","participant_id":"p1","turn_id":"00000000-0000-0000-0000-000000000001","source_session_id":"s-host"}],"next_cursor":"124"}""";

    public const string Membership =
        """{"group_id":"g1","role":"host","is_main":true,"participant_vendors":["claude","codex"],"left":false}""";

    /// <summary>A membership as a server without <c>left</c> sends it.</summary>
    public const string MembershipBeforeLeft =
        """{"group_id":"g1","role":"host","is_main":true,"participant_vendors":["claude","codex"]}""";

    public const string SubscribeRequest = """{"group_id":"g1"}""";
    public const string UnsubscribeRequest = """{"group_id":"g1"}""";
    public const string ChangedArgs = """{"group_id":"g1"}""";

    /// <summary>The listing row as it serialized before the capability fields existed.</summary>
    public const string ListedDaemonBeforeCapabilities =
        """{"name":"box","platform":"linux","repo_paths":["/repo"],"connected":true,"owner_user_id":"github:1","version":"1.2.3","supported_vendors":["claude"],"machine_id":"m1","vendor_models":null,"supports_account_launches":false,"vendor_models_by_account":null}""";

    public const string ListedDaemonWithCapabilities =
        """{"name":"box","platform":"linux","repo_paths":["/repo"],"connected":true,"owner_user_id":"github:1","version":"1.2.3","supported_vendors":["claude"],"machine_id":"m1","vendor_models":null,"supports_account_launches":false,"vendor_models_by_account":null,"capabilities":["shared-workspace/1"],"hosted_vendor_capabilities":{"claude":["resume/1"]}}""";
}
