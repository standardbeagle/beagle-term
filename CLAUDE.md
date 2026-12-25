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

**Process discipline.** Builds, tests, E2E and dev servers go through `tman` (see
AGENTS.md § Commands). Every tman call reaps orphans; raw `dotnet test` / `pnpm dev` do
not, and a long session of raw runs leaves generations of `dotnet watch` hosts squatting
:5280 and locking Debug DLLs. `tman hook pretooluse` is available as a Claude Code
PreToolUse hook that re-issues bare build/test commands through tman automatically.

On Windows: start long-lived servers **detached**, not via `run_in_background` — `tman run` is itself
the supervisor, so when the backgrounded shell is killed the runner dies and takes the
server with it. Use `Start-Process tman -ArgumentList 'run','--name','backend',...
-WindowStyle Hidden`. One-shot runs (`tman gate`, `tman e2e`) are fine in the foreground.

**Shells.** On Windows: the Bash tool is MINGW64 Git Bash — not WSL, and not ps-bash. Docker lives in
the WSL distro (`wsl.exe -d Ubuntu-24.04`). The PowerShell tool has PsBash loaded, which
**aliases `sed`/`grep`/`awk`/`head`/`tail`**; inlining one into a `wsl.exe -- bash -lc "…"`
string gets intercepted locally before wsl runs. Write a script file for real Linux work.
`Select-String` does not expand `**` globs — use the Grep tool.

**Prefer the dedicated tools** (Grep, Read, Edit, Glob) over shelling out.
