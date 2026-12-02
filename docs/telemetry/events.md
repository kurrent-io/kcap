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
