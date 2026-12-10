# Before releasing the switch to the `kcap` PostHog project

A release of the CLI and desktop app built from this catalog sends usage data to the `kcap` PostHog project
(id 371694) instead of Production (id 11377). Older builds keep sending their old events to Production. Do these
before that release ships.

## 1. Move anything that counts CLI events in Production

The account-dormancy emails decide whether a free workspace is in use partly from CLI events in Production,
`mcp_tool_called` among them. New builds stop sending `mcp_tool_called` and send `mcp_tools_daily` to `kcap`
instead, so a workspace used mostly through MCP tools would look dormant.

- Find the dormancy criterion (kcap-web, `docs/comms/`) and every other query, cohort or workflow in Production
  that reads `cli_*`, `cli_setup_*` or `mcp_tool_called`.
- Make each one also read the new events from `kcap` (`mcp_tools_daily` with its `org`, `cli_command_ran`), or
  base it on server events (`session_ingest_started`), which do not move.
- `mcp_tools_daily` for a day arrives after that day ends, with the device's next kcap run, so a criterion that
  reads it needs a window of at least two days. A device that runs kcap no more after that day never sends it, so
  check the chosen criterion against that case too.
- The nudge workflows (finish setup, first sessions, connect the daemon) read server events only and need no
  change.

## 2. Exclude developers' devices in `kcap`

Events in `kcap` are personless, so the person cohort in the project's test-account filter cannot match them.
A project admin adds an event-property filter to Project settings → Test account filters:
`distinct_id` *is not* each developer device id (read from `~/.config/kcap/telemetry-device.json`).

## 3. Dashboards

Build in `kcap` before the release, so the first week of data is read as it arrives:

- Install and setup funnel by `join_id` (`first_run` → `setup_started` → `setup_signin_finished` →
  `setup_finished`), and the desktop wizard by `setup_step_viewed.step`.
- Command usage by `app_version` and `os` (`cli_command_ran`), with a check for devices over 50 a day.
- MCP tool usage (`mcp_tools_daily`).
- Desktop use (`app_opened`, `tab_viewed`, `agent_attached`, `transcript_tool_used`, `settings_changed`,
  `tray_action`) and consent (`usage_data_switched`).

## 4. Confirm in PostHog

- Funnels and unique-device counts work on personless events.
- Whether `$groups.organization` on personless events shows in Group Analytics.
- The privacy policy covers one final `usage_data_switched` event sent when usage data is switched off, and an
  opt-out that pauses usage data under the same device id.
- An older build sharing the config directory clears only its own files on opt-out and saves no opt-out count. This
  build's spool and MCP ledger stay on disk until this build next reads the choice: it then clears both and stamps a
  fresh count, so nothing recorded before that opt-out is sent. Until then, they sit on disk unsent. An upgrade from an
  older build looks the same, so it drops that build's unsent spooled events once.

Every event and property is listed in [events.md](events.md).
