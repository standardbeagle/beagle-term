# Plan: competitive gaps (bterm.dev, Rex, herdr) and transfer rework

Date: 2026-11-07
Basis: web research on 2026-11-07 of bterm.dev (docs, CLI, MCP, changelog), Rex by Superlogical (docs), and herdr (README and docs). All three are agent-oriented terminal workspaces. The herdr video (https://www.youtube.com/watch?v=9_FzA-J9S2E, title "you need to use Herdr RIGHT NOW!!") could not be read: no transcript was retrievable. Everything about herdr below comes from its README and docs, not the video.

This is a plan, not a record of shipped work. Each item names what the research found and what must still be checked in our code. Items marked **audit** are claims about BeagleTerm that have not been verified.

## Decisions already made

- Our command-line tool is renamed from `bterm`, because bterm.dev ships an unrelated product with the same command and the name also collides inside our own docs (`bterm` the CLI versus BeagleTerm the app). New name: **`beaglectl`**. Environment variables keep the `BEAGLE_` prefix. The rename ships in the same change that packages the CLI, so the old name never reaches users.
- Folder sync uses delta transfer (only changed data crosses the link), and file copies compress when it saves noticeable time.

## What the others have that we lack

| Capability | bterm.dev | Rex | herdr | BeagleTerm today |
|---|---|---|---|---|
| MCP server so agents drive terminals | Yes, hosted and local stdio, 12 tools | Not found (agents use its CLI and a skill) | Socket API and CLI | No MCP server. A control socket and a CLI exist. |
| Scriptable CLI with `--json`, `send`, `output`/`capture`, `events`, `wait` | Yes | Yes | Yes | Partial: `exec`, `list`, `status`, `op *`, `activity *` |
| One-command agent setup (hooks and skill installed for you) | Claude Code hooks configured automatically | `rex skill setup` | Detects agents | `hooks print` prints config and never writes it |
| Program status reported over the terminal | Hooks | OSC 7501 draft protocol | Detected | OSC 9, 9;4, 777, 1337 BeagleState/BeagleStatus, plus prompt detection |
| Agents spawn panes, prompt each other, wait until another is blocked | MCP `create_session`, `split_pane`, `send_input`, `run_command` | CLI and Lua | CLI and socket | Not available |
| Shell integration (prompt marks, jump between prompts) | Command blocks | Prompt-to-prompt jumping | n/a | OSC 133 not interpreted |
| Splits, zoom, floating panes, tab reorder, key sequences, command palette | n/a | Yes | Yes (workspaces, tabs, panes, goto picker) | **Audit** |
| Command blocks: copy command with output, rerun, share | Yes | Blocks | n/a | **Audit** (executions are blocks, but copy, rerun and share are unverified) |
| Several machines in one window with a combined agent list | Devices | Remote hosts | Yes | Hosts are separate desktops. No combined agent view. |
| Scripting language | n/a | Lua 5.1 | Plugins | None |
| Web and mobile clients, no-VPN access | Yes (WebRTC, relay) | Mac, iOS, web, Tailscale | Terminal only | None. Windows 11 only. |
| Theme import (Ghostty, iTerm) | n/a | Yes | n/a | **Audit** |
| Machine-readable docs (`llms.txt`) | n/a | Yes | n/a | No |

## Where BeagleTerm is ahead

Automatic port forwarding for SSH hosts, drag-and-drop upload, server-side screen reattach, transcripts with resume after a daemon restart, live object widgets and git panels, bash plus PowerShell on every host, and a signed auto-update. Rex and bterm.dev documents no port forwarding or file transfer.

## Work, in order

### 1. Name and packaging (small)
Rename `tools/bterm` to `tools/beaglectl`; ship `beaglectl.exe` in the Windows package (Go build step, copy next to the app, PATH for spawned terminals, `verify-package.ps1` check, `setup-go` in the release workflow); cross-compile Linux builds into the session-server payloads so it exists on hosts. Update docs and the environment pages.

### 2. Agent control surface (large, the main competitive gap)
- Bring the CLI to parity with `send`, `output`/`capture`, `events` (NDJSON), `wait`, pane operations and `--json` everywhere, with stable exit codes. Operations that already exist on the daemon (`operation.*`, `process.*`) are reused; the CLI never reimplements them.
- Add an MCP server (stdio first, `beaglectl mcp`) exposing: list sessions and processes, run a command and capture output and exit code, send input, read output, wait for a state, kill. Reads and executions are separate scopes. Check ordering keys and the capability boundary for any new RPC.
- `beaglectl hooks install claude|codex|gemini` writes the hook configuration (with a dry run and a backup), instead of only printing it.

### 3. Transfer rework (the instruction of 2026-11-07)
Current state: WSL uses `rsync -a` or `cp -a`; SSH streams a gzip tar into `tar xzf -`; single-file `/upload` writes through `file.write` with no compression and a 50 MiB cap; there is no download of directories.
- **Folder sync is a delta sync.** Compare a manifest (path, size, mtime, and a hash where needed) with the host and send only what changed, with deletion as an explicit option. On WSL keep `rsync`. For SSH, use `rsync` on the host when it exists through the SSH exec channel, and fall back to the manifest delta over the tar stream when it does not. Windows has no rsync client, so a rolling-checksum delta for large changed files is optional and measured before it is built.
- **Compression only when it pays.** Skip already-compressed types (zip, gz, zst, jpg, png, mp4, pdf and similar); compress otherwise when the payload is large enough that the measured time saving exceeds the CPU cost; prefer zstd where both ends have it, else gzip. Apply the same rule to single files and to `/download`.
- **Remove the cap by streaming** single files through the same path instead of `file.write`.
- **Directory download** (`/sync down`) using the same engine in reverse.
- Tests: unchanged files transfer zero bytes; an interrupted sync resumes; incompressible files are not compressed; symlink and path-traversal protections from the current implementation are kept.

### 4. Workspace features (audit first)
Audit splits, zoom, floating panes, key sequences, command palette and the command-block actions in the frontend; list what is missing; then build the smallest set that makes the herdr-style workflow work: a sidebar of every agent across every host with working / blocked / done / idle, a goto picker that filters by state, and "wait until blocked" for agents. Much of the state already exists (`resolveActivityState`, the dock); the missing piece is one cross-host list.

### 5. Shell integration
Interpret OSC 133 in the server emulator and the frontend so prompts and command boundaries are known for PTY sessions; use it for prompt-to-prompt jumping and for exit status on PTY blocks. Emulator work lives in `third_party/XTerm.NET` and must be re-synced with the fork.

### 6. Smaller items
**Status 2026-11-09.** Shipped: `llms.txt` and `llms-full.txt` (generated from the docs collection; written but not built locally, which has Node 20 and Astro needs 22+, so CI is the first build), OSC 52 set in the live terminal (`osc52.ts`, set only, 256 KB cap, query refused; the server-side emulator still discards it, which only matters for a reattach snapshot). Ghostty and iTerm2 theme import (Settings > Appearance > file picker; terminal colours only, chrome keeps the dark/light base; stored in localStorage; unit-tested, not exercised in a live window). SSH auth: explicit credentials (a passphrase-protected key named) now keep the agent's keys, and an `<identity>-cert.pub` beside a key is offered as a `CertificateCredential` first (`ssh-pty.spec.ts` 11/11 against the Docker fixtures, which have no agent or certificate, so the new paths are only proven harmless, not exercised). Not done: surfacing the server's allowed methods on an auth failure (Tmds.Ssh 0.19 exposes no such list in the exception, so it needs a library change or a probe connect). OSC 133 first cut: the live terminal records a marker at each `OSC 133;A` prompt start and Ctrl+Shift+Up/Down scroll to the previous/next one (`shell-marks.ts`; needs a shell with integration emitting the marks; a reattach snapshot does not carry them because the server-side emulator does not interpret OSC 133, and exit status is shown only in the live terminal: `OSC 133;D;<code>` puts a green or red bar on the finished command's prompt line, via an xterm decoration; the server-side emulator keeps the status on the prompt line and the snapshot re-emits `D` after `A`, so a reattach shows it too; `shell-integration.spec.ts` 3/3). Report dialog: Settings > General > Report a problem (steps Settings aside and opens the form), `beaglectl report` (opens the form in the running window via `window:command`), docs page `reference/problem-report`, E2E `report-problem.spec.ts` (1/1). Screenshots for the docs page are not taken (they need the published app and Node 22 for the site).

Server-side OSC 133;A: the vendored emulator records a prompt start on its line (`BufferLine.IsPromptStart`) and `TerminalSerializer` re-emits it, so a reattach snapshot carries the marks the frontend jump uses (3 tests in `TerminalPromptMarkTests`; gate 4635 passed, 0 failed). A resize reflows lines into new ones and drops the marks. `Spawn_Env_*` ran on Linux (WSL, exported copy of HEAD, private NuGet cache): 1 passed, 0 skipped.

Live verification 2026-11-09 (backend-e2e + Vite + Chromium): `window-commands.spec.ts` runs the real `beaglectl` (`report`, `term rename`, `term split`, `term split --off`) against the control socket and the page reacts (2/2); `theme-import.spec.ts` imports a Ghostty file through Settings, checks `--term-bg`, removes it (1/1); `shell-integration.spec.ts` in a real bash PTY: OSC 52 sets the clipboard and a query leaves it alone, Ctrl+Shift+Up/Down jump between OSC 133 prompts (2/2). The docs site builds (21 pages, Node 22 via `npx node@22`) and emits `llms.txt` and `llms-full.txt`.

**Blocked or deferred, with reasons**
- Exit status on PTY blocks (OSC 133;D): not wired. The emulator keeps only `133;A`; `D;<code>` is parsed and dropped, and nothing yet puts the code on a block. Server-side `133;A` itself is done (below).
- SSH server's allowed methods on an auth failure: blocked on Tmds.Ssh 0.19, whose exceptions carry no method list; the only route is a probe connect that offers `none`, which is a new connection per failure and was judged not worth it without a library change.
- Everything shipped has now been exercised in a live window or a real build (see below); the only open items are the SSH allowed-methods list and the docs screenshots.

`llms.txt` and `.md` page output for the docs site; Ghostty and iTerm theme import (audit the current theme model first); OSC 52 clipboard set; agent-auth fixes from the 2026-11-07 SSH review (surface the server's allowed methods; keep agent keys when a passphrase-protected key is named; wire certificates).

## Out of scope for now
Web and mobile clients and peer-to-peer relay access (bterm.dev, Rex) are separate products of their own; a built-in Tailscale-style listener is the nearest cheap equivalent and is not planned.

## Gaps from the herdr-demo recreation write-up (revised 2026-11-07)

Source: `Downloads/Recreating the herdr demo with Beagle Term — plus agentic terminal comparison.md`, rewritten against this repo at commit `4200157`. The reference video is confirmed as NetworkChuck's "you need to use Herdr RIGHT NOW!!" (`9_FzA-J9S2E`, 20:31). Its competitor facts (stars, funding, other products' architecture) are third-party and unchecked here.

The write-up maps the video's 15 chapters to a 17-shot, 13-15 minute recording. Seven shots can be recorded today; the rest wait on the gaps below. IDs G1-G9 are unchanged; G10-G13 are new from the video.

| ID | Gap (shots) | Status | What exists | Work left |
|---|---|---|---|---|
| G5 | Agent-callable pane control (11, 12) | Shipped 2026-11-09 | `beaglectl term list/read/send/key/wait/kill` (daemon) plus `term rename <id> <name>` and `term split <id> \| --off` (MCP `terminal_rename`, `terminal_split`); `beaglectl mcp` exposes `terminal_*`, `run_command`, `operation_*`; `beaglectl skill install` writes the Claude Code skill; env-var contract resolved. Rename and split are the window's own state, so they travel over the GUI control socket as a `window:command` message that `lib/stores/window-commands.ts` applies (id = the daemon id `term list` prints, or the desktop's own) | Verified by unit tests (Go payload, frontend routing) only; not exercised against a live window. Both verbs need the window running (the daemon holds no names or split) |
| G9 | Objects an agent can read (15) | Shipped | MCP `powershell_exec` returns the typed objects a command produced as JSON; `beaglectl widget <id>` calls `widget.get` | None |
| G2 | OSC 7501 / 99 self-report (7, 8) | Shipped | `OscSignals` parses OSC 99 notifications and OSC 7501 state; `ManagedProcess` applies them | None |
| G1 | Detect bare `claude`/`codex` in a PTY pane (4, 7) | Shipped | Walks a shell pane's process tree to find a bare agent CLI (`cf34111`) | None |
| G12 | One-command agent setup (2) | Shipped | `beaglectl hooks install claude\|codex\|gemini` with dry run and backup | None |
| G3 | One agent list across desktops and hosts (7, 14) | Shipped 2026-11-09 | Status-bar counts ("N need you", "M working") over every desktop, remote ones included; the tooltip carries each waiting terminal's own words; a click opens the go-to overlay filtered to that state | Covers hosts that are open as desktops; a host that is not open is not listed |
| G10 | Go-to overlay with state filters and search (6, 9) | Shipped 2026-11-09 | `Ctrl+Alt+G` opens `GotoOverlay`: every terminal on every desktop, state chips with counts (`Alt+1-5`), word search over desktop, name, command, host and status | Search does not read screen contents |
| G11 | Split panes (4) | Shipped 2026-11-09 | `Ctrl+Alt+S` shows the next terminal of a desktop beside the foreground one, each in its own scrolling pane; clicking a pane focuses it (it becomes the foreground, so the command input targets it) and the panes keep their places. A draggable divider (or Left/Right arrows on it) resizes them; the split and its width are remembered per desktop in this browser profile across reloads. Frontend-only (`desktop-executions.ts` places blocks; `desktopStore.toggleSplit/focusSplitPane/splitPairFor`); E2E `split-panes.spec.ts` (2 tests) | Two panes only. The backend tile tree stays unused: a split is a view preference, not layout the daemon owns |
| G4 | Sound and jump-to-latest-blocked (8) | Shipped 2026-11-09 | Settings > "Sound when something needs you" (off by default) chimes when a terminal or agent starts waiting out of sight; `Ctrl+Alt+J` jumps to the next terminal that needs input, cycling | The OS notification click is the host's. A toast about a terminal now takes you to it |
| G6 | Child agent reports to its parent (12) | Shipped 2026-11-09 | `op start --report-to <id\|self>` links a child; its `activity report` (needs-input, idle) types one sanitized line into the parent, retrying past the ownership guard only because it is linked. `process.spawn` takes `env` limited to `BEAGLE_*` | Push a child's finish or question into the parent's input |
| G13 | Agent per git worktree (13) | Shipped 2026-11-09 | `/task <title> [--base ref] [-- cmd]` creates a branch and worktree (`git.worktree.add`) and starts `claude` in it; the task panel lists each task's branch; the go-to overlay labels each terminal with the task branch whose worktree contains its start directory (`branchForCwd`, deepest worktree wins; the branch is also searchable) | The label follows the directory a terminal was started in, not a later `cd`; the taskbar does not show it |
| G8 | Cross-machine agent addressing (14) | Shipped | Every `beaglectl term` and `op` verb and the MCP tools take `host` (`wsl://`, `ssh://`); `BeagleTerm.exe --open <wsl://\|ssh://\|workspace:// host>` starts the window with a terminal on that host | The flag is for a fresh start; it does not hand a host to an already-running window |
| G7 | Survive client close and daemon restart (3, 16) | Shipped, E2E verified | Journals; recovered chats with Resume | None. `BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/daemon-restart-recovery.spec.ts` (backend started as `backend-e2e`, which carries the mocks) passed 3/3 on 2026-11-09. Auto-update stops the local daemon by design (decided 2026-11-08) |

Shortest path to a full recording: G5 and G9 (shots 11, 12, 15), then G10 and G3 (shots 6, 7, 9), then G1 and G2.

Also from the write-up:
- Positioning: match the glance-and-route basics, then win on objects instead of text, Windows and PowerShell first, and one stack with agnt and LCI. Read the open protocols (OSC 7501/9/99/777, ACP).
- Windows rival to beat: Microsoft's Intelligent Terminal (ACP agent pane, failed-command hand-off, confirmation before agent-proposed commands). Add the last two to the audit list.
- bterm.dev has command blocks (copy, rerun, share) worth matching and no Windows client.
- Platforms: BeagleTerm is Windows 11 only today; demo copy must say so.
- Licence: none chosen (README). Decision for you.
- Recording notes: name the CLI `beaglectl`; Authenticode is absent so SmartScreen warns (trim that frame); after a daemon restart chats return read-only until Resume.

### Order
G5 and G9, then G10 and G3, then G2 and G1, then G12, G4, G7, G8, then G11, G13, G6.

## Open questions
1. ~~Licence for the public repo.~~ Decided 2026-11-08: Apache-2.0.
2. ~~Whether a Windows update should keep the local daemon alive.~~ Decided 2026-11-08: an update stops the local daemon. Local agents end with it; remote hosts are unaffected.
3. Full 14-chapter tutorial pacing, or a tighter 5-minute cut built around shot 15.
