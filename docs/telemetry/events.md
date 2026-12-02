# Usage-data events

This file is generated from the telemetry catalog in code (`TelemetryCatalog`); do not edit it by hand. Regenerate it by running `EventsFileTests` with `KCAP_UPDATE_EVENTS_FILE=1`. Usage data never carries names, emails, usernames, paths, repository or branch names, hostnames, URLs, free text, error messages, or ids of things users create. Allowed values are closed enums, bools, bounded integers, duration buckets and fixed-shape ids. Anything a spec does not declare is dropped before sending, and an enum value outside its list is sent as `other`.

## Shared properties

Every event may carry these.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `source` | enum | `cli`, `desktop`, `other` | Which client sent the event. |
| `app_version` | id | matches `^[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(-[0-9A-Za-z.-]{1,40})?$` | The client's release version, without build metadata. |
| `build_channel` | enum | `release`, `prerelease`, `other` | Whether the client is a release or a prerelease build. |
| `os` | enum | `windows`, `macos`, `linux`, `other` | The operating system. |
| `os_major` | int | 0 to 999 | The operating system's major version. |
| `arch` | enum | `x64`, `arm64`, `x86`, `arm`, `other` | The process architecture. |
| `edition` | enum | `cloud`, `self_hosted`, `local`, `none`, `other` | The edition of the server the client talks to. |
| `logged_in` | bool | `true`, `false` | Whether the client holds a token for its server. |
| `is_ci` | bool | `true`, `false` | Whether the client runs in CI. |
| `is_headless` | bool | `true`, `false` | Whether the client runs without a display. |
| `org` | id | matches `^[a-z0-9][a-z0-9-]{0,62}$` | The tenant slug of a *.kcap.ai server, also sent as the organization group. |
| `join_id` | id | matches `^[0-9a-f]{32}$` | The key that joins a setup or login run to its browser visit. |
| `site_variant` | enum | `legacy`, `redesign`, `other` | The website variant the browser visit saw. |
| `web_device_id_capacitor` | id | matches `^[A-Za-z0-9_-]{1,64}$` | The browser's device id on the product site. |
| `web_device_id_www` | id | matches `^[A-Za-z0-9_-]{1,64}$` | The browser's device id on the marketing site. |

## `first_run`

- **Question:** How many new devices install kcap, per edition and OS?
- **Sources:** cli, desktop
- **Fires:** Once per device, when the usage-data notice is shown.
- **Must not fire:** From an MCP server, an app-spawned child, or while a usage-data choice is pending.
- **Volume:** One per device, ever.
- **Read by:** Install and activation insights.

No properties beyond the shared ones.

## `setup_started`

- **Question:** How many start setup, and from what state?
- **Sources:** cli, desktop
- **Fires:** `kcap setup` begins; the desktop wizard opens.
- **Must not fire:** For `kcap login`; again on Back.
- **Volume:** < 1 per device per day.
- **Read by:** Install and setup funnel.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `has_existing_profile` | bool | `true`, `false` | Whether a profile was already configured (cli). |
| `server_url_provided` | bool | `true`, `false` | Whether the server was named on the command line (cli). |
| `no_prompt` | bool | `true`, `false` | Whether the run may ask nothing (cli). |

## `setup_step_viewed`

- **Question:** Where in the wizard do people drop off?
- **Sources:** desktop
- **Fires:** A wizard page is shown.
- **Must not fire:** Twice in a row for the same page.
- **Volume:** < 10 per wizard run, once per page shown.
- **Read by:** Wizard step funnel.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `step` | enum | `edition`, `install`, `signin`, `harnesses`, `intelligence`, `import`, `privacy`, `done`, `other` | The page shown. |
| `entry` | enum | `nav`, `restore`, `other` | `restore` when the wizard opened on a page other than its first, else `nav`. |
| `direction` | enum | `forward`, `back`, `other` | `back` when the page comes before the previous one, else `forward`. |

## `setup_edition_offered`

- **Question:** Denominator for the edition choice.
- **Sources:** cli, desktop
- **Fires:** The edition picker is shown, once per run.
- **Must not fire:** When the edition came from a flag or an existing profile.
- **Volume:** < 1 per device per day.
- **Read by:** Edition choice.

No properties beyond the shared ones.

## `setup_edition_chosen`

- **Question:** Which edition do people pick?
- **Sources:** cli, desktop
- **Fires:** An edition is picked, again after Back.
- **Must not fire:** Without a picker shown.
- **Volume:** < 1 per device per day.
- **Read by:** Edition choice.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `edition` | enum | `local`, `cloud`, `existing_workspace`, `other` | The edition picked. |

## `setup_local_install_finished`

- **Question:** Does the local install work, and why not?
- **Sources:** desktop
- **Fires:** A local install attempt settles.
- **Must not fire:** When the app's own quit ended it.
- **Volume:** < 3 per wizard run, once per attempt.
- **Read by:** Local install health.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `result` | enum | `success`, `error`, `cancelled` | Whether the install committed. |
| `plan` | enum | `fresh`, `reused`, `recovered`, `other` | What a committed install did. |
| `error_kind` | enum | `unsupported_platform`, `musl_unsupported`, `socket_path_too_long`, `unsafe_root`, `registry_unreadable`, `config_unreadable`, `other_server`, `leftover_state`, `answer_required`, `invalid_arguments`, `lifecycle_busy`, `bundle_not_published`, `download_failed`, `verification_failed`, `start_failed`, `not_our_server`, `commit_failed`, `recovery_failed`, `cancelled`, `client_below_floor`, `server_missing`, `service_missing`, `recovery_restart_failed`, `cli_missing`, `spawn_failed`, `no_failure_line`, `other` | The installer's failure code, or what the app saw instead. |
| `locked` | bool | `true`, `false` | Whether the wizard can no longer go back to the edition choice. |
| `attempt` | enum | `1`, `2`, `3_plus`, `other` | Which attempt this was in the app run. |
| `duration_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | How long the attempt took. |

## `setup_signin_started`

- **Question:** Denominator for sign-in.
- **Sources:** cli, desktop
- **Fires:** Sign-in opens.
- **Must not fire:** On a token refresh.
- **Volume:** < 1 per device per day.
- **Read by:** Sign-in health.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `mode` | enum | `browser`, `device`, `paste`, `other` | How the sign-in authenticates. |
| `provider` | enum | `github`, `workos`, `other` | The identity provider; `other` while a pasted server has not said. |

## `setup_signin_finished`

- **Question:** Does sign-in succeed, per provider, and do people land with a workspace?
- **Sources:** cli, desktop
- **Fires:** Sign-in settles.
- **Must not fire:** On a token refresh.
- **Volume:** < 1 per device per day.
- **Read by:** Sign-in health.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `result` | enum | `success`, `error`, `cancelled` | Whether the user signed in. |
| `provider` | enum | `github`, `workos`, `other` | The identity provider. |
| `error_kind` | enum | `denied`, `failed`, `other` | Why sign-in did not succeed. |
| `has_workspace` | bool | `true`, `false` | Whether the account has a workspace to land in; absent when listing them failed. |
| `duration_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | How long sign-in took from opening. |

## `setup_workspace_offered`

- **Question:** Denominator for creating a workspace.
- **Sources:** cli
- **Fires:** Setup offers to create a workspace.
- **Must not fire:** —
- **Volume:** < 1 per device per day.
- **Read by:** Workspace creation.

No properties beyond the shared ones.

## `setup_workspace_answered`

- **Question:** Do people create one, decline, or point at an existing one?
- **Sources:** cli
- **Fires:** The offer is answered.
- **Must not fire:** —
- **Volume:** < 1 per device per day.
- **Read by:** Workspace creation.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `choice` | enum | `create`, `decline`, `existing`, `other` | The answer. |

## `setup_workspace_finished`

- **Question:** Does creating a workspace work, and why not?
- **Sources:** cli
- **Fires:** Provisioning settles, including failures before the request.
- **Must not fire:** —
- **Volume:** < 1 per device per day.
- **Read by:** Workspace creation.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `result` | enum | `success`, `error`, `cancelled` | Whether the workspace was created. |
| `error_kind` | enum | `invalid_name`, `name_taken`, `name_reserved`, `invite_required`, `invalid_code`, `code_exhausted`, `free_unavailable`, `forbidden`, `unreachable`, `timeout`, `server_error`, `other` | Why it was not. |
| `duration_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | How long provisioning took from the request. |

## `setup_daemon_finished`

- **Question:** Does the wizard get the daemon running?
- **Sources:** desktop
- **Fires:** The wizard's daemon step settles.
- **Must not fire:** Outside the wizard.
- **Volume:** < 1 per device per day.
- **Read by:** Wizard step funnel.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `result` | enum | `success`, `error`, `cancelled` | Whether the daemon came up enabled. |
| `already_running` | bool | `true`, `false` | Whether it was enabled before setup and setup changed nothing. |
| `error_kind` | enum | `cli_missing`, `requires_sign_in`, `no_server_configured`, `binary_unresolved`, `status_unknown`, `transaction_active`, `identity_mismatch`, `orphan_label`, `stale_marker`, `running_unconfirmed`, `stopped`, `not_installed`, `other` | The state the wizard left an unsatisfied daemon in. |

## `setup_finished`

- **Question:** How does setup end, where, and how long does it take?
- **Sources:** cli, desktop
- **Fires:** `kcap setup` exits however it exits; the wizard closes.
- **Must not fire:** Twice for one run.
- **Volume:** < 1 per device per day.
- **Read by:** Install and setup funnel.

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `result` | enum | `success`, `error`, `cancelled` | How setup ended: a wizard closed before its last page is `cancelled`. |
| `edition` | enum | `cloud`, `self_hosted`, `local`, `none`, `other` | The edition of the server setup ended on. |
| `step` | enum | `edition`, `install`, `signin`, `harnesses`, `intelligence`, `import`, `privacy`, `done`, `other` | The wizard page it closed on (desktop). |
| `agents_configured` | int | 0 to 50 | How many coding agents setup connected. |
| `duration_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | How long setup took from its start. |

## `cli_command_ran`

- **Question:** Which commands are used, by version and OS, and which fail?
- **Sources:** cli
- **Fires:** A reportable command exits.
- **Must not fire:** For hooks, `watch`, MCP servers or anything the desktop app spawns.
- **Volume:** 5–30 per device per day; a dashboard check flags devices over 50
- **Read by:** Command usage by version and OS

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `command` | enum | `--help`, `--version`, `-h`, `-v`, `agent`, `allow`, `artefact`, `cleanup`, `config`, `copilot-finalize`, `curate`, `cursor`, `cursor-verify-appendonly`, `daemon`, `disable`, `errors`, `eval`, `feedback`, `generate-title`, `generate-whats-done`, `grok-bot`, `help`, `hide`, `hook`, `ide`, `ignore`, `import`, `local`, `login`, `logout`, `mcp`, `muse-assistant`, `page`, `permission-request`, `plugin`, `profile`, `project`, `projects`, `recap`, `refresh-token`, `remap`, `repos`, `review`, `sessions`, `set-title`, `setup`, `sharing`, `status`, `uninstall`, `update`, `use`, `validate-plan`, `watch`, `whoami`, `unknown`, `other` | The command's verb. |
| `subcommand` | enum | `add`, `apply`, `candidates`, `consent`, `delete`, `help`, `install`, `list`, `logs`, `open`, `publish`, `remove`, `restart`, `reviewer`, `set`, `share`, `show`, `start`, `status`, `stop`, `unset`, `other` | The subcommand, for verbs that take a fixed one. |
| `result` | enum | `success`, `error`, `cancelled` | Exit 0 is `success`, 130 `cancelled`, anything else `error`. |
| `exit_code` | int | 0 to 255 | The process exit code. |
| `duration_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | How long the command ran. |

## `mcp_tools_daily`

- **Question:** Which kcap MCP tools do agents use, and which fail?
- **Sources:** cli
- **Fires:** Once per device, server and tool per UTC day, sent by the next kcap run.
- **Must not fire:** Per call.
- **Volume:** One per tool used per day
- **Read by:** MCP tool usage

| Property | Type | Allowed values | Description |
| --- | --- | --- | --- |
| `server` | enum | `kcap-sessions`, `kcap-judge`, `kcap-flow-result`, `kcap-pass`, `kcap-flows`, `kcap-memory`, `kcap-workitems`, `kcap-plans`, `kcap-handoff`, `kcap-analytics`, `kcap-pages`, `kcap-sharing`, `kcap-knowledge`, `kcap-review`, `other` | The kcap MCP server. |
| `tool` | enum | `adjust_skill_members`, `append_memory_entry`, `approve_pass`, `archive_memory`, `await_page_responses`, `cancel_wakeup`, `cancel_work_item_eval`, `catch_me_up`, `claim_loose_end`, `close_flow`, `close_loose_end`, `close_page_responses`, `close_review_flow`, `continue_session`, `curate_fact_cluster`, `declare_loose_end`, `declare_plan_document`, `declare_work_breakdown`, `declare_work_incomplete`, `declare_work_item`, `declare_work_relation`, `detach_work_item`, `dismiss_next_work`, `edit_skill_body`, `find_colleague`, `get_analytics_schema`, `get_connection`, `get_declared_plans`, `get_eval_report`, `get_file_context`, `get_flow_definition`, `get_flow_status`, `get_memory`, `get_next_work`, `get_page`, `get_page_guide`, `get_page_results`, `get_plan`, `get_pr_summary`, `get_review_flow_status`, `get_session_errors`, `get_session_evals`, `get_session_recap`, `get_session_summary`, `get_session_transcript`, `get_session_work_items`, `get_skill`, `get_tool_result`, `get_transcript`, `get_turn`, `get_work_item_eval`, `get_work_item_topology`, `list_authorizations`, `list_calls`, `list_dismissed_next_work`, `list_eval_runs`, `list_facts`, `list_flow_definitions`, `list_loose_ends`, `list_memory_entries`, `list_my_pages`, `list_pr_files`, `list_repo_plans`, `list_repo_sessions`, `list_reviewer_vendors`, `list_sessions`, `list_sharing_grants`, `list_skills`, `list_sources`, `list_start_agent_options`, `list_turns`, `list_wakeups`, `list_work_item_evals`, `merge_work_item`, `message`, `open_page`, `pass`, `pass_status`, `publish_page`, `query_analytics`, `read_body`, `read_events`, `release_loose_end`, `remove_sharing_grant`, `reopen_loose_end`, `reopen_memory_entry`, `request_work_item_eval`, `rescope_memory`, `restore_next_work`, `retract_work_breakdown`, `retract_work_relation`, `save_memory`, `schedule_wakeup`, `search_context`, `search_facts`, `search_memories`, `search_pages`, `search_session`, `search_sessions`, `search_sharing_candidates`, `send_flow_message`, `send_to_participant`, `set_plan_tasks`, `set_sharing_grant`, `settle_memory_entry`, `start_agent`, `start_flow`, `start_review_flow`, `submit_review_result`, `submit_review_round`, `summarize_calls`, `transition_skill`, `update_memory`, `update_plan_task`, `what_else`, `other` | The tool called. |
| `calls` | int | 0 to 1000000 | Calls that day, capped at the maximum. |
| `errors` | int | 0 to 1000000 | Calls that returned an error. |
| `p50_bucket` | enum | `lt_1s`, `1_5s`, `5_30s`, `30s_2m`, `2_10m`, `gt_10m` | The duration bucket holding the median call. |
