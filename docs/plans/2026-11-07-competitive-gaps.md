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
`llms.txt` and `.md` page output for the docs site; Ghostty and iTerm theme import (audit the current theme model first); OSC 52 clipboard set; agent-auth fixes from the 2026-11-07 SSH review (surface the server's allowed methods; keep agent keys when a passphrase-protected key is named; wire certificates).

## Out of scope for now
Web and mobile clients and peer-to-peer relay access (bterm.dev, Rex) are separate products of their own; a built-in Tailscale-style listener is the nearest cheap equivalent and is not planned.

## Gaps from the herdr-demo recreation write-up (added 2026-11-07)

Source: `Downloads/Recreating the herdr demo with Beagle Term — plus agentic terminal comparison.md` (Nov 7, 2026). Its author could not open this repo or the video tab, so it assumed a herdr launch demo, and every BeagleTerm claim in it is marked "verify". Its competitor facts (star counts, funding, plugin counts, Rex architecture) are third-party and unchecked here. Its sources embed a different YouTube video (PlN86TvzGy4) than the one you gave (9_FzA-J9S2E), so the shot list below reproduces herdr's launch demo, not necessarily your video.

The demo's one idea is "a glance tells you which agent needs you". Its eight gaps, with what this repo already does:

| # | Gap (demo shot) | What the repo has today | Work |
|---|---|---|---|
| G1 | Zero-config agent detection by process name and screen patterns for working / blocked / done / idle (shots 3-4) | Agent chats (`/acp`, `/claude`, `/copilot`) report state through `resolveActivityState`. A bare `claude` or `codex` started in an ordinary PTY pane is **not** detected (not verified; audit). | Detect agent CLIs in PTY panes (`claude`, `codex`, `copilot`, `opencode`, `gemini`, `kimi`) by process name plus screen heuristics, feeding the same activity vocabulary. |
| G2 | Accept OSC 7501 and OSC 9/99/777 so self-reporting agents win over heuristics (shots 3-4) | OSC 9, 9;4, 777 and 1337 BeagleState/BeagleStatus are read. 99 and 7501 are not. | Add OSC 99 and OSC 7501 (`state=blocked:app=name`) to the emulator observer; self-report outranks heuristics. |
| G3 | Agent rail: per-pane badge, workspace roll-up count, latest status text (shots 2-4) | State ring, dock and desktop-tab attention exist. No single list of every agent across desktops and hosts. | One cross-desktop, cross-host agent list with counts and last status line (same item as section 4). |
| G4 | Attention routing: toast and optional sound on a background state change; jump to the latest blocked pane (shot 5) | `attention.svelte.ts` escalates to the tab and the OS. Sound and a jump-to-latest-blocked shortcut are not verified. | Audit; add a sound option and a jump-to-latest-blocked action; click on a toast focuses the pane. |
| G5 | Agent-callable pane CLI: `split`, `run`, `send`, `read-screen`, `wait --until blocked\|done`, `close`, all with `--json`, scoped by env vars injected into each pane (shot 6) | `beaglectl` has `exec`, `list`, `status`, `op *`, `activity *`. No split, close, read-screen or wait. The panes already export `BEAGLE_SOCKET`, `BEAGLE_KEY` and `BEAGLE_SESSION`; the SDKs read different names (`BEAGLE_TERMINAL_SOCKET`/`AUTH`). | Section 2, widened: add pane verbs, `wait`, `--json`, one env-var contract, and the same verbs as MCP tools. Fix the SDK/app variable-name mismatch in the same change. |
| G6 | Agents running agents: `run --bg` a helper agent, steer it, receive its final report (optional) | Not present. | After G5: background run, `send` to it, and `wait` plus `output` to collect the report. |
| G7 | Persistence: agents survive client close and app update (shot 7) | Agent chats survive a client disconnect (journals) and a daemon restart (recovered, read-only, Resume). Windows auto-update ends the local daemon by design, so update is **not** survivable for local agents. Not yet checked: a bare agent CLI in a PTY across a client restart. | E2E script for the demo beat (kill client, relaunch, agent still mid-task). Decide whether update should keep the local daemon alive. |
| G8 | SSH remote into the sidebar: remote workspaces beside local ones (shot 8) | Remote hosts connect and appear as desktops. A `beagle --remote ssh://…` launch flag is not verified. | Audit; add the cross-host list from G3 and a launch argument that opens a host. |
| G9 | Widget output an agent can read: the object behind each widget as JSON over MCP or CLI (shot 9, the BeagleTerm-only act) | Objects are rendered as widgets; no agent-facing read of them. | MCP tool and `beaglectl objects --json` returning the typed objects of a command's execution. This is the product's differentiator, so it goes with the MCP server. |

Also from the write-up:
- Positioning: match the glance-and-route basics, then win on objects instead of text, Windows and PowerShell first, and one stack with agnt and LCI. Read the open protocols (OSC 7501/9/99/777, ACP) so agents that report to herdr or cmux light up here with no work.
- Windows rival to beat: Microsoft's Intelligent Terminal (ACP agent pane, failed-command hand-off, confirmation before running agent-proposed commands). Failed-command hand-off to an agent and confirmation cards are not features here; add them to the audit list.
- Platforms: the write-up's closing line promises macOS and Linux clients. BeagleTerm is Windows 11 only today; do not claim otherwise in any demo copy.
- Licence: the write-up asks whether the product is free and open source. No licence is chosen (the README says so). That is a decision for you, and it shapes the comparison table.

### Recreation script
The write-up's ten-shot script (about 3:15) is usable once G1-G5 and G9 exist. Shots 1, 2, 7 and 10 need no new features; shot 8 needs G8. Record against a throwaway repo with a planted fake secret and one outdated dependency so shot 6 always has something to find. Name the CLI `beaglectl` in all narration and captions, not the write-up's placeholder `beagle`.

### Order
G5 and G9 first (the CLI, MCP server and object read; the same change as section 2), then G2 and G1, then G3 and G4, then G7 and G8, then G6.

## Open questions
1. Which video is the reference? The write-up links PlN86TvzGy4; you gave 9_FzA-J9S2E. A transcript or step list for 9_FzA-J9S2E would settle it.
2. Licence for the public repo.
3. Whether a Windows update should keep the local daemon (and so running local agents) alive.
