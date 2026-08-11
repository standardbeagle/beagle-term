@AGENTS.md

## Claude Code specifics

**Skills** — use these instead of improvising the pattern:
`/add-widget` (rich output type, full stack) · `/add-handler` (backend message handler) ·
`/add-store` (Svelte 5 rune store) · `/add-service` (BeagleTerm.Services) ·
`/add-e2e-test` (Playwright) · `/run-e2e` · `/docker-fixtures` (SSH/PTY fixture lifecycle) ·
`/domain-transport` · `/domain-sessions` · `/domain-frontend` · `/domain-widgets` ·
`/domain-powershell` · `/domain-remote-deploy` · `/domain-e2e-tests`

The `domain-*` guides carry pre-change checklists. Treat a checklist item that contradicts
the code as suspect — verify against source before "fixing" working code to match it.

**Shells.** The Bash tool is MINGW64 Git Bash — not WSL, and not ps-bash. Docker lives in
the WSL distro (`wsl.exe -d Ubuntu-24.04`). The PowerShell tool has PsBash loaded, which
**aliases `sed`/`grep`/`awk`/`head`/`tail`**; inlining one into a `wsl.exe -- bash -lc "…"`
string gets intercepted locally before wsl runs. Write a script file for real Linux work.
`Select-String` does not expand `**` globs — use the Grep tool.

**Prefer the dedicated tools** (Grep, Read, Edit, Glob) over shelling out.
