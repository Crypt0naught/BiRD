# BiRD status bridge for Codex

`brd-mcp` exposes one read-only MCP tool, `bird_status`. Its launch arguments
bind it to one machine label and one existing private BiRD pairing. Tool calls
take no arguments. The bridge verifies the host's certificate pin and reports
authenticated status through Nest at TCP 443.

Run this on the approved executor. Supply the existing owner-only
workstation pairing path locally. Keep the pairing outside source control.

~~~powershell
codex mcp add bird_host -- "C:/path/to/brd-mcp.exe" "WINDOWS-HOST" "C:/private/workstation.json"
~~~

In that Codex session, call `bird_status` to verify the workstation.
For a project-scoped setup, use `.codex/config.toml` on the executor.
An approved remote executor can use its registered `environment_id`.
[OpenAI Docs for Codex MCP](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)

The bridge requires a checked-in host and an approved route to Nest.
It uses local stdio and exposes no network listener.
