# Agent chats: input mid-turn, surviving upgrades, showing the project, and matching the terminal

Status: plan, not implemented. A five-member council (opus, astra, neon, fable, glm) wrote it on
2026-12-12, working from `origin/main` b8c43236. It was revised the same day when the user changed
direction (§0), and the revision went through a second scored critique round (§10). Implementation starts
from the phased plan in §7.

## 0. Direction

**Two commands only.** In the user's words: "/claude and /acp are the only adapters we support", and
"remove the shortcuts other then /claude and /acp". There is no `/pilot`, `/copilot` or `/agy`.

**The Copilot SDK is being removed** in a separate PR (`refactor/cull-copilot-sdk`). Every other agent
runs inside `/acp` through its own ACP mode:
- **Copilot CLI** speaks ACP natively.
- **Antigravity (`agy`)** has an official Google ACP agent. T3 Code runs it (pingdotgg/t3code PR #9348;
  t3.codes/docs/providers-antigravity). Google staff are reported to have confirmed on X that this use is
  allowed; add the link before this plan is merged.
- **opencode**, which the user also runs, uses `opencode acp`. It is already the default agent in
  `AcpAgentRegistry` (`AcpAgentRegistry.cs:28-29`).
- **Codex** runs through the `codex-acp` adapter. It is maintained under the ACP project, not by OpenAI:
  github.com/agentclientprotocol/codex-acp, moved from zed-industries/codex-acp, which is now archived
  (read 2026-12-12). It is launched as `codex-acp`, or `npx -y @agentclientprotocol/codex-acp`. It bundles
  a compatible Codex and accepts `CODEX_PATH`. Its README lists images, client MCP servers, sandbox modes
  as session options, and slash commands including `/compact`, `/review` and `/goal`.
- **Cursor CLI** has a native `agent acp` subcommand, announced on the Cursor forum on 2026-03-04. Zed's
  agent page lists agent, plan and ask modes, MCP, `allow-once` / `allow-always` / `reject-once`, the
  auth method `cursor_login` (also `agent login` and `CURSOR_API_KEY`), and the blocking extension
  methods `cursor/ask_question` and `cursor/create_plan`. Cursor's own ACP docs page redirected when
  fetched, so these details are taken from search snippets and Zed. They are verified per agent at
  registry time (§3).
- **Gemini CLI** is end-of-life ("agy has replaced it"). It is not a target.

**The north star is PTY parity:** "as fully featured as running the pty versions of everything". A "PTY
version" is the same CLI (`claude`, `copilot`, `agy`, `opencode`, `codex`, or Cursor's `agent`) running in a
BeagleTerm terminal, which is how the user works today.

**Priorities:**
- **P0** is the user's two pain points: updating in the middle of work, and project/git state. It also
  includes choosing the agent inside `/acp`, because it replaces three commands.
- **P1** is the largest parity gaps.
- **P2** covers depth and spikes.

## 1. Scope

| Adapter | Path through the code | Agent process |
|---|---|---|
| `/acp [agent] [args]` | `AcpChat.svelte` → `AcpMessageHandler` (GUI) → `AcpRpcHandler` → `Core/Acp/AcpService.cs` | a bare child `Process` of the daemon (`AcpConnection.cs:103-123`) |
| `/claude [prompt]` | `ClaudeChat.svelte` → `process.spawn {usePty:false}`, running `claude --input-format stream-json --output-format stream-json --verbose --permission-prompt-tool stdio --print` (`claude-pty.ts:35-41`) | a pipes `ManagedProcess` |
| shared shell | `AiChat.svelte` + `AiChatSession` (`stores/ai-chat.svelte.ts`), `agent-chat-lifecycle.ts` | — |

## 2. The pain points, as the code shows them

### 2.1 "I can't update in the middle of work"

The user confirmed this means both mid-turn input and upgrading, with upgrades first (D1).

**(a) You cannot type while the agent works.**
- The GUI blocks it. `AiChat.svelte:387` returns early while `session.isProcessing`, and the textarea is
  `disabled` (`:564-566`).
- The ACP daemon path refuses a second prompt (`AcpService.cs:454-470`).
- The `/claude` daemon path accepts it (`ManagedProcess.cs:732`). An overlapping start marks the turn
  count uncertain (`AgentTurnState.cs:118-122`).
- In a terminal, every one of these CLIs takes input at any time.

**(b) An upgrade either asks or cuts the chat off.**
- A live upgrade moves PTY terminals, so a terminal agent keeps running (`docs/design/live-upgrade.md`).
- An ACP chat never moves. It is recorded in the ledger and recovered from its transcript
  (`SessionServer.LiveUpgrade.cs:516-518`).
- A `/claude` chat moves only when the PTY host runs it. The host defaults to `IsWindows()`
  (`PtyHost/PtyHostRouting.cs:39-45`).
- Any live chat, even an idle one, makes the upgrade ask. `LiveUpgradePolicy.IsNoImpact` requires
  `chats == 0` (`Core/Utilities/LiveUpgradePolicy.cs:43-44`).
- After a restart:
  - Idle chats come back read-only.
  - Auto-resume applies only to working or waiting chats (`ShutdownLedger.cs:340-369`).
  - The turn in flight and any pending permission are lost.
  - An ACP agent without `loadSession` silently starts a fresh `session/new` (`AcpService.cs:319-357`).

### 2.2 "There isn't project/folder/git state"

- **Terminals have a place.** Since #240/#243 the daemon computes one for each terminal: `ProcessCwd`,
  then `PlaceWireOf`, then `process.activity {project, branch, folder}`. The rail, tile, dock and Inbox
  show it.
- **Chats show nothing.**
  - The chat header has no project, branch or folder (`AiChat.svelte:636-644`).
  - `NodeRow` skips agent rows for the place line (`:131`).
  - The frontend guesses a chat's project from `agentCwd`/`launchCwd` (`process-identity.ts:54-56`), and a
    fresh `/acp` chat has neither.
- **No place has git status.** Nothing computes dirty or ahead/behind for a place, although
  `GitWorktreeOps.Inspect` already parses all of it (`Capabilities/GitWorktreeOps.cs:91-117`).
  `isLinkedWorktree` is not on the place wire.
- **No working-directory choice at start.** Nothing lets the user pick the folder when a chat starts
  (`overlay-manager.svelte.ts:546-570`).

## 3. Principles

- **The daemon owns decisions.** That covers the queue, upgrade impact, a chat's place, git summary and
  environment, and which agent to start. The GUI renders and sends intents.
- **One shell, one behaviour.** An adapter declares capabilities. It never has its own copy of a shared
  feature.
- **Parity means the same agent, the same configuration and the same identity.** The chat sees what the
  same CLI in a terminal sees. Anything a chat cannot render goes to a terminal (§4.5) and is never faked.
- **Never claim more than the mechanism proves.**
  - A queued prompt is not a steer.
  - A resume is eligible to be attempted until a load succeeds, not before.
  - A possibly delivered prompt is never replayed silently.
  - BeagleTerm never invents a permission grant the agent did not offer.
- **Verify per agent.** Each agent's launch flags, login command, resume semantics and ACP capabilities
  are recorded in `AcpAgentRegistry` after a probe. Nothing is assumed from another agent or from a
  third-party integration.

## 4. PTY parity

**The comparison column** is the same CLI in a BeagleTerm terminal. That CLI has everything it ships
natively, plus the terminal environment built by `PtyEnvironment.Build` (`PtyEnvironment.cs:28-120`):
- `bctl` on PATH and the daemon socket;
- `CLAUDE_CODE_PLUGIN_DIRS` (`AgentPluginEnvironment.Apply`, `:117`), which is Claude-specific;
- `BEAGLE_PROCESS_TOKEN`;
- the session's environment overlay and its `auto` secrets.

It also survives live upgrades, has a daemon place and attention state, appears to `process_list`,
`terminal_*` and messaging, and can be watched from the phone.

**Marks:** ✅ at parity · ◐ partial · ❌ missing · ? not verified in the code.

### 4.1 `/acp` versus copilot, agy, opencode, codex and cursor in a PTY

| Row | PTY | `/acp` | Gap (code) | Fix | Pri |
|---|---|---|---|---|---|
| Choosing the agent | type `copilot`, `agy`, `opencode`, `codex` or `agent` | ◐ | You must type the CLI: `/acp copilot` (`Terminal.svelte:145-158`). Bare `/acp` runs `BEAGLE_ACP_COMMAND`, else opencode. The registry knows only opencode, gemini and goose (`AcpAgentRegistry.cs:28-34`) | Add registry entries for copilot, agy, codex (`codex-acp`, a separate binary from `codex`) and cursor (`agent acp`), each with its ACP flags, install probe and login command, verified per agent. This is a Phase-1 item whether or not the cull PR adds them. Drop gemini. `/acp <agent>` starts that agent directly. Bare `/acp` decides in this order: `BEAGLE_ACP_COMMAND` if set; otherwise a picker with the agent last used in this project on this host preselected, so Enter starts it, with type-to-filter; with one agent installed it starts that agent. Agents not installed are greyed, with an install hint. The daemon stores "last agent per host and project" | **P0** (picker and last-used); P1 (install state) |
| Launch flags, extra directories | any flags | ✅ | `/acp <cli> args…` passes the arguments through (`Terminal.svelte:151-156`) | — | — |
| Slash commands | all | ◐ | Only what the agent advertises through `available_commands_update` (`AcpChat.svelte:854`) | A terminal for the rest (§4.5) | P2 |
| Model / mode switching (opencode build/plan, Copilot plan/autopilot, agy approval modes, codex sandbox modes, cursor agent/plan/ask) | ✅ | ◐ | Only `configOptions` through `session/set_config_option` (`AcpService.cs:566`). `modes` is not parsed (`:381`); `session/set_mode` and `set_model` are not implemented | Parse `modes`, implement both, and show them in the existing pickers | P1 |
| Permission prompts | ✅ | ✅ | The agent's own options, including allow-always when offered (`AcpChat.svelte:934-967`) | — | — |
| Interrupt | ✅ | ✅ | `session/cancel` (`AcpService.cs:523-539`) | — | — |
| Typing mid-turn | ✅ | ❌ | GUI and daemon both refuse | The daemon queue (§6.1). Steer is not in scope; see §5 P2 | **P0** |
| Resume after restart | `--resume` | ◐ | `session/load` only with `loadSession`, else a silent fresh session (`AcpService.cs:319-357`) | Honest resume (§6.2 D) | **P0** |
| Session history (resume an older session) | picker | ❌ | `acp:list` is used only for restore | List the agent's sessions when the agent offers that, otherwise the chats this daemon recorded; start or resume from the picker | P2 |
| Fork, rewind / checkpoints | per CLI | ❌ | Not in ACP v1 as BeagleTerm speaks it | A terminal (§4.5) | P2 |
| File @-mentions | ✅ | ❌ | Text-only prompt `[{type:"text"}]` (`AcpService.cs:481-485`) | An `@` picker scoped to the host and cwd, sent as `resource_link` or path text | P1 |
| Images | ✅ | ❌ | `promptCapabilities` is never read | Read it at initialize; paste or drop image blocks where the agent accepts them | P1 |
| Plan / todo display | ✅ | ◐ | ACP `plan` updates render with done/total (`AcpActivity.svelte:143-160`). Cursor's `cursor/create_plan` and `cursor/ask_question` are extension methods that block until the client answers, and BeagleTerm does not implement them | Implement both, mapping onto the plan list and the question card. A blocked extension request must never leave the turn hanging silently: reply "unsupported" until it is implemented | P1 |
| Thinking | ✅ | ? | `agent_thought_chunk` is a handled update (`AcpChat.svelte:236-241`); its rendering is not verified | Verify; show it collapsed | P2 |
| Tool calls and command output | live in the terminal | ◐ | Tool rows with status and output (`AcpActivity.svelte:162-241`). No client `terminal` capability (`AcpService.cs:307-311`) | Spike: do copilot, agy or opencode request client `terminal/*`? Implement it only for agents that do | P2 (spike) |
| Diffs | the CLI's own | ❌ | A `diff` result shows only its path (`AcpActivity.svelte:76-80`) | Render `oldText`/`newText` inline, with "open in editor". The agent's own permission flow remains the review; BeagleTerm adds no write gate | P1 |
| Context management (`/compact`, `/clear`) | ✅ | ◐ | Only what the agent advertises as a command | Covered by the slash-command row | P2 |
| Usage, cost | footer | ◐ | `usage_update` gives context, cost and tokens (`acp-usage.ts:11-25`) when the agent sends it | Show "not reported" rather than zero | P2 |
| Agent's own MCP configuration | ✅ | ? | The agent loads its own configuration, as its CLI does; verify per agent | Record the result in the registry | P1 (verify) |
| BeagleTerm's tools (notices, questions, surfaces) | via `bctl mcp` or the plugin | ✅ (D7; notices — surfaces wait on the process record) | `mcpServers = []` (`AcpService.cs:338,343,355`). The agent has no `BEAGLE_PROCESS_TOKEN`, so even a `bctl` it found would carry no identity | Pass `bctl mcp` in `mcpServers`, with `BEAGLE_PROCESS_TOKEN` in that entry's `env`. Skip it when the agent's own configuration already registers beagleterm | **P1, first** |
| Environment and identity | full `PtyEnvironment` | ✅ (D7) | A bare `ProcessStartInfo` that inherits the daemon's environment, with only `CLAUDECODE` and `CLAUDE_CODE_ENTRYPOINT` cleared (`AcpConnection.cs:103-123`) | Build the agent's environment with `BuildProcessEnvironment(autoSecrets:false)`, as `/claude` does, and issue a process token. `CLAUDE_CODE_PLUGIN_DIRS` helps only Claude-compatible agents; for Copilot, agy, opencode, codex and cursor, MCP (row above) is the channel | **P1, first** |
| Attention, `process_list`, messaging, `terminal_wait` | ✅ | ◐ | The chat shell has StateRing and attention. The agent is not a daemon process record, so the rail's process views, `process_list`, `events_watch` and mailboxes cannot see it | Register the ACP child as a daemon process record (id, token, place, activity). Whether that is a `ManagedProcess` or a lighter record is left to the implementer: `ManagedProcess`'s byte ring and turn heuristics do not fit JSON-RPC | P1 |
| Sign-in (agy, Copilot, opencode, codex, cursor) | interactive | ◐ | `authMethods` are parsed and `authenticate` is sent (`AcpService.cs:313-316,690-696`). A method that needs a terminal shows only its description | **P0:** recognise the auth-required error and `authMethods`, and show a card naming what to run. **P1:** a terminal beside the chat runs the agent's login command from the registry, and the chat retries `session/new` when it exits, keeping the typed prompt | **P0** / P1 |
| Survives upgrades | moves | ❌ | Never moves (`live-upgrade.md` §4, §8) | P0: classify and defer (§6.2). A live move is a P2 spike (D11) | **P0** / P2 |
| Project/branch/git place | ✅ | ❌ | No place push | §6.3 | **P0** |
| Errors and stderr | visible | ? | Not verified how agent stderr reaches the chat | Show the agent's last stderr lines when it exits or fails | P2 |
| Phone `/m/` | read-only watch | ❌ | Chats are not rendered | Read-only chat at P1; answering permissions from the phone at P2 | P1 / P2 |

**Shipped (D10).** Bare `/acp` asks the session's host (`acp.agents {cwd}`, unordered). The daemon answers from
`AcpAgentChoice` (`BeagleTerm.Core/Acp`): `useEnvCommand` when `BEAGLE_ACP_COMMAND` is set, and the frontend
then opens the chat with no picker. Otherwise it returns the registry's offered agents, the project's
`lastAgentId`, and a `preselect` (the last agent when offered, else opencode). `AcpAgentPicker.svelte` renders
that: Enter starts the preselected agent, arrows and typing filter, Esc cancels, and each row shows the
display name and install hint. The last agent is the daemon's fact. `AcpRpcHandler` records the registry
id a chat resolved to once its create commits. The key is the project registry's key for the chat's cwd.
The record lives in `acp-agents.db` beside `projects.db` (`AcpLastAgentStore`: bounded at 2000 projects,
least recently used goes first, in memory if the file cannot be opened). A create that names no agent
(`bctl chat open` without `--agent`) starts what the picker would preselect. `/acp <name>` and
`/acp <cli> args…` are unchanged. Not built: install state (greyed agents, starting the only installed
agent automatically), which is P1.

### 4.2 `/claude` versus claude in a PTY

| Row | PTY | `/claude` | Gap (code) | Fix | Pri |
|---|---|---|---|---|---|
| Launch flags, extra directories (`--model`, `--add-dir`, …) | ✅ | ❌ | Text after `/claude` is the prompt, and `args: []` (`Terminal.svelte:120-130`) | `/claude -- <flags> [prompt]`, or a launch-options row in the start chip; the daemon validates the flags against the stream-json set | P1 |
| Slash commands | all | ◐ | The headless list from `initialize` (`ClaudeChat.svelte:334-336,707-715`). Interactive-only commands (`/login`, `/config`, the `/mcp` UI, `/rewind`) do not work under `--print` | "Open in terminal" (§4.5) | P1 |
| Model / mode / plan mode | ✅ | ✅ | `set_model`, `apply_flag_settings`, `set_permission_mode` (`ClaudeChat.svelte:736-769`); six modes (`claude-messages.ts:544-551`) | — | — |
| Permission "always" | ✅ | ◐ | `PermissionDialog` offers Approve/Deny only | "Always allow", using the permission suggestions the CLI sends with its request. These are the CLI's own rules, not BeagleTerm's | P1 |
| Structured questions (AskUserQuestion) | ✅ | ✅ | `QuestionDialog` (`ClaudeChat.svelte:1526-1532`) | — | — |
| Interrupt | ✅ | ✅ | `interrupt` control request | — | — |
| Typing mid-turn | queues | ❌ | Blocked in the GUI | The daemon queue (§6.1) | **P0** |
| Resume after restart | ✅ | ◐ | `--resume <id>` (`ClaudeChat.svelte:470-475`); a fallback to a fresh session is not labelled | Honest resume (§6.2 D) | **P0** |
| Resume an older conversation | `/resume` picker | ✅ | `/resume`, or Resume on an empty chat (chat-threads.md §4.6); shown as resumed only once the CLI proved it | — | — |
| Rewind / checkpoints | `/rewind`, Esc Esc | ❌ | Interactive only | "Open in terminal" (§4.5) | P1 |
| Edit the previous prompt, prompt history | Esc Esc, ↑ | ❌ | Not offered | ↑ recalls the last prompts; "Edit and resend" after Stop or an error | P2 |
| Fork | `--fork-session` | ✅ | "Copy to new worktree" in the resume list, or from a folder that is gone (chat-threads.md §4.6) | A copy in the same folder is not offered | — |
| File @-mentions | ✅ | ❌ | String content only (`claude-pty.ts:70-73`) | An `@` picker sending path text | P1 |
| Images | paste | ❌ | String content only | Image content blocks in the stream-json user message; paste and drop | P1 |
| `!` shell commands | ✅ | ❌ | Not offered | "Run in terminal beside": BeagleTerm's terminal is the better shell | P2 |
| Text while it is written | ✅ | ✅ | `--include-partial-messages`; the daemon passes the pieces on and keeps none (`PassingLines.cs`) | — | — |
| Tool history, plan / todo, thinking, subagents | ✅ | ✅ | An entry per tool call, built in the window from the stream (`claude-transcript.ts`, `chat-turns.ts`), folded to a line; subagents hold their own calls; Ctrl+O opens or folds all | — | — |
| Diffs | `/diff` | ◐ | Each Edit, MultiEdit and Write shows its change, from the CLI's structured patch where it sends one (`utils/tool-call.ts`). No diff of the whole session | — | P2 |
| MCP, hooks, plugins, skills | ✅ | ✅ | A pipes spawn goes through `BuildProcessEnvironment` → `PtyEnvironment.Build` → `AgentPluginEnvironment.Apply` (`SessionManagerInstance.cs:1630`, `PtyEnvironment.cs:117`), with a process token. The CLI loads its own MCP configuration. Only `auto` secrets are withheld, on purpose (`SessionManagerInstance.cs`, `BuildProcessEnvironment`) | An E2E check that a plugin hook fires in a `/claude` chat | P2 |
| Attention, `process_list`, messaging | ✅ | ✅ | A `ManagedProcess` with a token | — | — |
| Context management (`/compact`, `/clear`) | ✅ | ? | Depends on the headless command list | Verify; otherwise use a terminal | P2 |
| Usage, cost | ✅ | ✅ | Usage, `total_cost_usd`, context window and quotas (`ClaudeChat.svelte:909-974`) | — | — |
| Sign-in | `/login` | ❌ | No handling | **P0:** recognise the auth failure and say what to run. **P1:** a terminal beside the chat runs Claude's login, and the chat restarts. The command is recorded once it is verified, not assumed | **P0** / P1 |
| Survives upgrades | moves | ◐ | Moves only where the PTY host runs, which is the Windows local daemon | Pipes through the PTY host everywhere after a soak (D5, decided); start the soak in phase 1 | P1 |
| Project/branch/git place | ✅ | ◐ | The daemon place exists, but `NodeRow` and the header skip it | §6.3 | **P0** |
| Phone `/m/` | read-only watch | ❌ | Chats are not rendered | Same as ACP | P1 / P2 |

### 4.3 The largest parity gaps, ranked

1. **Typing mid-turn and surviving upgrades** (P0). Missing on both adapters.
2. **Project, branch and git state** (P0). Missing on both.
3. **Choosing the agent in `/acp`, and knowing when it needs a sign-in** (P0). With the shortcuts gone,
   bare `/acp` must start Copilot, agy, opencode, Codex or Cursor as fast as typing their names. A logged-out agent must
   say so rather than fail.
4. **ACP agents run outside BeagleTerm** (P1, first). They have no `bctl mcp`, no token and no
   environment, so an `/acp` agent cannot post a notice or ask a question in the window.
5. **What the agent changed** (P1). `/claude` shows each change in its tool call. `/acp` does not: see §4.4.
6. **What you can send** (P1). Neither adapter takes `@` or images, and `/claude` takes no flags.
7. **What the chat cannot do** (P1). A terminal fallback covers `/rewind`, `/login`, `/config` and the rest.

### 4.4 What ACP cannot express, and what BeagleTerm has simply not built

**Not in ACP v1 as BeagleTerm speaks it:**
- fork;
- rewind and checkpoints;
- interactive commands the agent does not advertise;
- the CLI's own TUI.

These go to a terminal (§4.5).

**Missing from BeagleTerm's implementation, not from ACP:**
- `session/set_mode` and `set_model`;
- `promptCapabilities` (images and resources);
- `mcpServers`;
- the client `terminal` capability.

These are built (§4.1).

**What `/acp` shows less of than `/claude`.** The two share the chat, so live text, the Interrupted mark, Ctrl+O, prices as text and
"Waiting for you" are the same. Its work lines come from the daemon's turn folds, which carry a call's title, kind, state and time, and not
its diff or output (an agent's terminals are shown); ACP names no subagent and no model that answered in place of the chosen one.

### 4.5 The fallback: open the chat in a terminal

A header action, capability-gated per agent:

- **`/claude`, same session (P1).**
  1. The daemon waits for the turn to settle, or the user confirms a Stop. It never cancels work silently.
  2. It ends the pipes process and spawns `claude --resume <session_id>` in a terminal beside the chat,
     in the same cwd.
  3. When that terminal exits, "Back to chat" resumes the session over stream-json.
  4. The two never run the same session at once.

  **Shipped (D8, `/claude`).** One daemon RPC, `process.handover {processId, to: "terminal"|"chat",
  confirmStop?}` (`ProcessRpcHandler.ClaudeTerminal`), with the state in `ClaudeTerminalHandovers`. To the
  terminal: refused mid-turn (`turn-running`) unless the user confirmed the Stop, which interrupts the turn
  and waits for it to end (a turn that will not end changes nothing); refused before the CLI has named its
  conversation; then the chat's CLI is ended (not killed as a close: transcript, resume record and queue
  stay) and `claude <the user's flags> --resume <id>` starts in a PTY in the chat's cwd on the chat's
  session manager, without the stream-json protocol flags. The window shows it as an inline terminal in
  the chat owner's transcript, split beside the chat, and the chat shows "Continuing in a terminal" with
  Back to chat disabled until the daemon says the terminal has exited (`canReturn`). Back to chat starts
  the stream-json CLI with `--resume`, seeded with the old chat's transcript plus a
  `system/beagleterm_handover` marker, and adopts the queue (`adoptQueueOf`, proven on the init, else
  paused as a fresh conversation, which the chat also says). The queue takes prompts while the chat is in
  the terminal and sends nothing (paused `InTerminal`; interrupt/sendNow/resend refused). Exclusion is the
  daemon's: one handover per chat and per conversation, no Back to chat while the terminal lives, and any
  other `/claude --resume` of that conversation is refused (`conversation-in-terminal`). Every change is a
  `process.handover` notification to every window, and the state rides `process.transcript` and
  `process.attach`, so a reload in any phase shows it. Closing the chat ends the handover; the terminal
  keeps running as the user's.
- **ACP agents, plain terminal (P1).** A terminal beside the chat runs the agent's CLI in the same cwd,
  for login, configuration and anything else. The chat keeps running; nothing is handed over.
- **ACP agents, same-session handover (P2, per agent).** Only where a probe proves the agent's CLI can
  resume its ACP session id, recorded in the registry. "Back to chat" is offered only where the reverse
  is proven too.

### 4.6 Conversation shape: conversation in front, work summarized between turns

The user, verbatim: "the tool calls should collapse more and responses should be much closer to back and
forth text responses, with visual work summaries between the interaction, show current work progress vs.
estimates and summaries of highlights of the work to date."

This applies to both adapters through the shared `AiChat` shell. The daemon reduces and decides; the GUI
and `/m/` only render. Where the two adapters differ, they differ at ONE point, a mapper from each wire to
a common turn-event shape. Nothing after the mapper branches on adapter.

#### Today

- **ACP is half way there, in the frontend.**
  - `AcpActivity.svelte` folds a turn's finished tool calls into one "done bar" with kind icons, a count,
    a failed count and the wall-clock span (`AcpActivity.svelte:95-118`, `:278-300`).
  - The bar re-collapses when a new turn starts (`:113-117`).
  - Its batch markers sit in the transcript (`AcpChat.svelte:122-136`; the shell's `toolBatch` snippet,
    `AiChat.svelte:75`, `:708-709`).
  - It is reduced in the frontend from raw `acp.update` events, so any other client (`/m/`, `bctl`)
    would have to rebuild it.
  - **What the daemon has.** It types ACP tool events by title, `rawInput` and status
    (`AcpService.cs:813-825`). It does not type `kind`, `locations` or diff content, but the raw update is
    raised before typing (`SessionUpdateReceived`, `:788`), so they are available.
- **`/claude` has none of it.** It shows a single transient "active tool" line (`ClaudeChat.svelte:830-835`).
  - The daemon reads `/claude` turn state (`ClaudeTurnTail`, `AgentTurnState`), but not individual tools.
  - Nothing parses TodoWrite or the Task* tools.
- **Plan progress.** ACP renders `plan` with done/total (`AcpActivity.svelte:143-160`). No estimates exist
  anywhere: `AgentStatsStrip` shows time, turns, tokens and cost (`agent-stats.svelte.ts:277-341`).

#### What others ship

Sources were read on 2026-12-12 unless a date is given.

- **Claude Code Desktop** (code.claude.com/docs, desktop).
  - Normal view: "tool calls collapsed into summaries, with full text responses". Verbose shows every
    call. Ctrl+O cycles between them.
  - A Changes card with `+N −M` opens per-file diffs.
  - Recap, a model-written "while you were away" line, from about April 2026 per the what's-new digests
    (unverified date).
- **Cursor** (cursor.com/changelog, 3.4, 2026-05-13). A "Compact chat responses" setting: Compact, Balanced
  or Detailed tool traces.
- **Codex** (github.com/openai/codex releases).
  - `/diff` beside the chat (rust-v0.174.0, 2026-12-04).
  - Worktree-wide diff (0.175.0, 2026-12-09).
- **T3 Code** (github.com/pingdotgg/t3code).
  - Work-log groups collapsed by default (PR #1345).
  - The header reads "N tool calls" and shows the latest entry. A settled turn folds behind "Worked for
    30s", or "You stopped after Xs" (PR #3022).
  - Q&A cards are kept out of the folds (PR #4506).
- **Not found:** none of these products shows progress against a time estimate.

#### Behaviour

1. **One fold per turn (P0, daemon-reduced).**
   - A turn's tool calls fold into ONE line, with typed counts and a small bar for the edit share: "Edited
     4 files · ran 3 commands (1 failed) · read 12 files · 41s".
   - **During the turn**, the line counts up live and shows the latest call, as T3 does.
   - **After the turn**, it settles to the counts. Clicking it expands the rows in order.
   - **Never folded:**
     - a failed tool (the line turns red and the failure row stays under it);
     - a permission prompt;
     - an agent question (`AskUserQuestion`, `cursor/ask_question`);
     - the running call.
   - **Edge cases:**
     - A text-only turn has no fold at all.
     - A Claude Task subagent's calls fold under its parent row, and they count in the totals.
   - **What the daemon emits.** It owns the reduction and emits `chat.turn` events: `running`, then a final
     `completed` / `stopped` / `failed`. Each carries the counts, the latest call, and the fold membership
     of every message. The GUI and `/m/` render the same event, and neither reduces raw events.
   - `AcpActivity`'s frontend reduction is deleted, not kept beside the new one (single source of truth).
2. **Back-and-forth order (P0).**
   - A settled turn reads: your message, the work fold, the agent's answer, the work card. This order is
     chronological, as in Claude Desktop and T3. The user chose this order (D17).
   - **Interim prose** goes inside the fold only when it is short narration: under 300 characters and not
     a question. Longer interim prose stays in front. Hiding a finding because of where it falls in the
     turn is the failure to avoid. The daemon marks which messages are inside the fold.
   - Thinking stays folded (§4.1).
   - A stopped turn says so: "You stopped after 2m 10s", with what it had done until then.
3. **A work card after each turn that did work (P1, daemon).**
   - The `completed` / `stopped` / `failed` `chat.turn` event carries the card:
     - `files: [{path, added, removed, net|edits}]`;
     - `commands: [{cmd, exit, ms}]`;
     - `tests: [{cmd, exit}]`;
     - `plan: {done, total, steps: [{id, doneAt}]}`;
     - `elapsed`, `waitingMs` (time spent in `needs-input`);
     - `endState`, `agent`, `model`, and `cost?`.
   - **Storage.** Cards are persisted in their own TranscriptStore kind (`turns`, keyed by chat id). They
     never go into the pipes ring, whose bytes are Claude's line protocol.
   - **Replay.** They are replayed on attach. A chat that predates the feature, or a recovered one, gets
     its cards rebuilt by the same reducer from its acp transcript or pipes ring. A chat that cannot be
     rebuilt shows raw rows.
   - **Files, net and not churn.**
     - At turn start in a git repo, the daemon records a baseline without touching the tree
       (`git stash create`, or `HEAD` when clean).
     - At turn end, `git diff --numstat <baseline>` gives net ± for the files the agent's own tool events
       named.
     - Other files that changed in the tree during the turn are listed apart as "also changed in the
       tree". They are never attributed, because another chat or the user may share the worktree.
     - Outside git, counts come from the edit events and are labelled "edits". A Claude Write over an
       existing file has no old content, so it shows "±?", never the whole file as added.
     - This is new work. `GitWorktreeOps` (`:91-117`) gives dirty, ahead and behind, but no per-file
       counts.
   - **Diff on click.** The turn's net diff (baseline to turn end), kept as the two tree refs. If the file
     has changed since, the card says so.
   - **Commands.** Commands come from execute-kind tools, with their exit status and duration.
   - **Tests.** A test is a command that matches a built-in runner list (`dotnet test`, `pnpm test`,
     `go test`, `pytest`, `cargo test`, `tman gate`, …). Only its exit status is shown. Test counts are
     never shown, because nothing parses them. A per-project runner setting is added only when a miss is
     reported.
   - **Visual encoding.**
     - Files are rows with a ± proportion bar.
     - Commands carry pass/fail badges.
     - The plan is a step bar.
     - The card uses the surfaces card vocabulary, so it renders on `/m/` once `/m/` renders surface cards.
       If it does not yet, that is listed as work.
     - Colours come from `activity-state.ts`.
   - **The normalized event.** The mapper output is
     `{kind: edit|read|execute|search|fetch|think|other, paths?, diff?, exit?, startedAt, endedAt, status}`:
     - from ACP `tool_call` (`kind`, `locations`, diff content, read from the raw update);
     - from Claude `tool_use` / `tool_result` (Edit/MultiEdit → edit, Bash → execute, Read/Grep/Glob → read,
       Task → a parent row).
4. **Progress, then estimates (progress P1, estimates P2).**
   - **P1.** A step bar from the agent's plan, plus elapsed time:
     - ACP `plan`;
     - Claude TodoWrite and the Task* tools (the daemon has to start parsing these);
     - Cursor `cursor/create_plan` once implemented.
   - With no plan, it shows only elapsed time and the counts.
   - **P2: an estimate, from one source only.** This agent's own history in this project:
     - per-step durations recorded from step transitions, with time spent in `needs-input` left out;
     - shown as a range, for example "3/5 steps · 4m · typical total 7–10m (from 23 steps)";
     - an overrun state when elapsed time passes the range;
     - before 10 steps are recorded, it says "no estimate yet: 3 of 10 steps recorded".
   - **Suppressed** for a turn whose plan total changed mid-turn.
   - **Never**:
     - from another agent or project;
     - without its sample;
     - from a model call.
   - Overrunning the range stays `working`, never `stalled`: stalled is measured from the last output.
5. **Highlights of the work to date (P1 derived; recap opt-in).**
   - A running summary per chat, reduced from the turn cards by the daemon and persisted with them.
   - **Where it shows (P1).** A strip pinned at the top of the chat, collapsed to one line by default
     (D13), and on `/m/`. The rail hover card and the agent detail carousel (#253) are P2.
   - **Contents:**
     - files changed most (net);
     - plan steps done;
     - commits and PRs, from confirmed outcomes (a new `HEAD` after `git commit`, a PR URL in `gh`'s
       output), never from the command alone;
     - test commands that went from failing to passing ("`pnpm test` failed in turn 3, passed in
       turn 5");
     - **and regressions**: a test command that went from passing to failing, or a failed command never
       followed by a success. A summary of only the good news is not honest.
   - Time and cost stay in `AgentStatsStrip` and are not repeated here.
   - **Agent-written highlights** come only from what the agent already posts through `bctl mcp`
     (notices, `activity_report`; D7), attributed to the agent.
   - An opt-in "ask for a recap" button sends a visible prompt. Its reply is labelled a recap, never mixed
     with the derived facts (D14).

#### Shipped (items 1–2, ACP; the `/claude` mapper without its delivery)

- **The reducer** is `ChatTurnFold` (`src/BeagleTerm.Core/Agents/Turns/`): one turn, fed the common
  turn-event calls (`Text`, `ToolStarted`, `ToolUpdated`, `AwaitUser`, `UserAnswered`, `End`). Its
  snapshot carries the typed counts (distinct files for edits and reads), the latest call, the rows
  (capped at 200, the rest counted), the turn's text segments with their fold membership, and the
  anchor segment the fold line sits before. Narration is prose a call followed that is under 300
  characters and does not end in `?`. A failed call, a call awaiting a permission prompt, a `question`
  call and (while running) the running call are never folded. At the end an open call becomes
  `interrupted`. A text-only turn has no fold; a stopped one always has one, so it can say "You stopped
  after …".
- **Mappers**: `AcpTurnMapper` (raw `session/update` plus the permission request) and
  `ClaudeTurnMapper` (one stream-json line). Nothing after them branches on the adapter.
- **ACP delivery**: `AcpTurnTracker` (one per `AcpService`, in the daemon's `AcpRpcHandler` and in the
  GUI's no-bridge `LocalAcpChannel`) sends `acp.turnFold {sessionId, fold}`. A running fold is sent
  unjournaled, only when a call starts or changes (never for streamed output or prose), and is restated
  in `acp.attached.turnFold`. The final fold (`completed` / `stopped` / `failed`, from the idle's
  outcome; an agent exit is `failed`) is journaled and goes out ahead of `acp.idle`, so an attach replay
  and a recovered chat's transcript render their turns folded with no second reducer. `acp.delta` now
  carries `segKey`, the text segment the prose belongs to; the window starts a new message per segment
  and the fold names messages by that key.
- **Rendering**: `AiChat.svelte` lays the transcript out with `layoutTranscript`
  (`lib/stores/chat-turn-fold.ts`) and draws `ai/TurnFold.svelte`, a button with `aria-expanded`. The
  open state lives on the session. `AcpActivity.svelte` keeps only the plan and the silence diagnostic;
  its tool-call reduction, batch markers and done bar are deleted.
- **Deviations**:
  - The event is `acp.turnFold`, not `chat.turn`: `process.turn` already names the B11 turn state, and
    every other ACP notification is `acp.*`.
  - Turns are not yet persisted in their own `turns` kind. The final fold rides the ACP journal, which
    is enough for items 1–2. The `turns` kind arrives with the P1 card.
  - A chat recorded before this shipped replays its prose with no fold and no tool rows; there is no
    raw-row fallback.
  - `/claude`: the mapper and its tests ship. Feeding it from the pipes read loop, the
    `process.turnFold` notification and its GUI relay, the rebuild from the ring on attach, and
    `ClaudeChat.svelte` keying its messages by message id are a follow-up. `/claude` keeps its single
    "active tool" line until then.
  - Thinking is left as it was: ACP's reasoning toggle is outside the fold.

#### Where this lives

| Piece | Owner |
|---|---|
| the per-adapter mapper to the turn event (the one adapter seam) | daemon, at ingestion |
| fold membership, live counts, card, baseline and net ±, plan steps, estimate with its sample, highlights | daemon; persisted (`turns`); replayed on attach; sent to every window, `/m/` and `bctl` |
| fold line, card and strip rendering, the density setting (P2) | `AiChat.svelte`, the shared shell |

#### Exit

- **P0:**
  - A `/claude` turn and an `/acp codex` turn that each make 20 tool calls read as: your message, one fold
    line, the answer.
  - A failure or prompt stays visible.
  - `/m/` shows the same fold.
- **P1:**
  - The same turns end with a card with net ± that opens the turn's diff.
  - The highlights strip lists a regression as plainly as a win.
- **P2:** every estimate shows a range and its sample count, and none appears before 10 steps.

## 5. Priorities

**P0 (phase 1)**
- conversation shape: one daemon-reduced fold per turn and a back-and-forth transcript, for both adapters
  (§4.6, 1–2);
- the daemon queue (§6.1);
- upgrade classification, defer, ready-on-return and honest resume (§6.2);
- place and git summary for both adapters (§6.3; D6 decided);
- `--cwd` and the editable start chip;
- choosing the agent in `/acp`: registry entries, the picker, last-used;
- sign-in detection.

**P1**
- ACP environment, token and `bctl mcp` (first);
- per-turn work cards with net ±, plan progress, and derived highlights including regressions (§4.6, 3–5);
- Cursor's `cursor/create_plan` and `cursor/ask_question`;
- ACP process record (attention, `process_list`, messaging);
- ACP modes;
- terminal fallback: `/claude` same-session, ACP plain terminal;
- sign-in through a terminal;
- `/claude` launch flags;
- diffs and one tool timeline (`/claude` first: its data is already on the wire);
- `@` and images;
- `/claude` "Always allow";
- `/claude` through the PTY host on WSL/SSH;
- phone read-only chats;
- picker install state.

**P2**
- history-based estimates (§4.6, 4), the density setting, highlights on the rail and carousel;
- worktree task at chat start;
- session history picker and fork for `/acp` (`/claude` has both: chat-threads.md §4.6);
- prompt history and edit/resend;
- thinking;
- ACP `terminal/*` (only if an agent needs it);
- ACP same-session handover per agent;
- answering permissions from the phone;
- stderr on failure;
- steer as a per-agent pass-through, once probed (Copilot CLI 1.0.125 accepts mid-turn follow-ups over
  ACP);
- the ACP live-move spike (D11).

**Cut from this plan (second round):**
- Daemon-synthesised "Allow for this chat" for agents that offer no allow-always. It invents a grant.
- A daemon-held "Review writes" gate. It duplicates the agent's permission flow, and many agents write
  through their own tools.
- Transcript search, export and a Chats list. A terminal has no equivalent, so they are not parity
  items; they go to the general backlog.

## 6. The P0 work

### 6.1 Typing mid-turn: a daemon-owned queue (D2 decided)

**Behaviour**
- The composer is never disabled.
- Enter queues while a turn runs. An answer to an agent's question still goes to the question.
- **Ctrl+Enter is "Interrupt & send".** It cancels the turn. The prompt is sent only once the daemon sees
  that turn end by cancellation; if no confirmation comes, it stays queued and the queue pauses.
- Queued prompts appear as chips with Edit, Remove and Send now. The state ring shows a count.

**Draining rules**
- The queue drains one item only after a turn ends normally.
- It pauses on:
  - Stop;
  - an error or failed turn;
  - a pending permission or question;
  - a disconnect;
  - an agent exit;
  - a resume that fell back to a fresh session. The user decides whether the queued work still makes
    sense.
- **A pending upgrade holds the queue at turn end** (§6.2 C). The upgrade runs, then the queue drains.
  So a busy queue never starves an upgrade.

**Storage**
- Each item has a stable id and a state: `queued → dispatching → delivered | uncertain`.
- They live in a small per-chat queue file beside the transcript (`TranscriptStore` directory, kind
  `queue`). They are not appended to the transcript, which is append-only core data.
- The daemon records `dispatching` before writing to the agent. An item found in `dispatching` after a
  crash becomes "Delivery uncertain", with Resend and Discard, and is never replayed automatically.

**Daemon ownership**
- One RPC, `chat.queue {op}`, on the chat's conversation ordering chain. The queue rides on attach and is
  published to every window.
- **ACP** drains through `StartTurn`; the "still answering" guard stays as an internal check.
- **`/claude`**: the daemon builds the stream-json user message itself and calls `WriteTurnStart` after
  a confirmed turn end. Dispatch never depends on an attached `ClaudeChat.svelte`.

**Testing**: one E2E spec per adapter against a fake ACP agent and a fake claude, plus a manual smoke
test with the real copilot, agy and opencode.

**Shipped (D2a, ACP).**
- **Core**: `ChatQueueService` (`src/BeagleTerm.SessionServer/ChatQueue/`) owns every decision. An agent
  plugs in through `IChatQueueAgent`: turn running, question pending, start a turn, interrupt. ACP's
  adapter is `AcpChatQueueAgent`. The agent's facts arrive through `On…` methods. The user's ops arrive
  through `ApplyAsync`.
- **RPC**: named `acp.queue {sessionId, op, text?, itemId?}`, not `chat.queue`. It rides the ACP
  conversation chain. The ops are `add`, `interrupt`, `sendNow`, `remove`, `edit`, `resume`, `resend`
  and `discard`. The reply carries the queue.
- **Notifications**: each change goes to the chat's holder as an unjournaled `acp.queue` notification
  (`{sessionId, queue, sent?}`, through `AgentSurface.SendUnjournaled`). `sent` is the prompt just handed
  to the agent; the window shows it as the user's message. The queue also rides `acp.attached`.
  `acp.created` says `queues: true`. A chat with no daemon behind it (`LocalAcpChannel`) has no queue,
  so it keeps the old closed composer.
- **Turn outcomes**: ACP turns now end `cancelled` when `stopReason` says so, or when the prompt fails
  after an Abort. They used to end `done`. Interrupt & send fires on `cancelled` or `done`; it also
  accepts a turn that finished before the cancel landed. Without a turn end within 15 s, the queue
  pauses.
- **Permission prompts**: a permission prompt is a sticky pause, which the user ends with Continue (the
  conservative reading). The idle a resumed `session/load` announces raises no completed-turn count,
  so it does not drain the queue.
- **Disconnect**: does not pause. A detached chat keeps draining, because the agent belongs to the
  daemon.
- **Upgrades**: any shutdown or upgrade plan (`ShutdownPlanner.HasPlan`) holds the queue at turn end.
  It is not a pause. The plan is polled every 2 s while a queue is held, so the planner needs no new
  event.
- **Restarts**: a queue read back after a restart waits for its chat ("Restored after a restart"), and an
  item found `dispatching` becomes `uncertain`. `acp.create {adoptQueueOf}` moves a recovered chat's
  queue to its restart. Only a chat whose agent is gone gives up its queue. When Retry asks for another
  agent after the first one was up and had taken the queue, the first gives it back to the old chat and is
  stopped before the second loads the conversation. Its continuation goes back too, unless that turn had
  ended. An agent another window holds keeps what it has ([states](../states/chat-queue-retry.md)). The
  rule is the same for a restart and a live upgrade, and for both surfaces:
  - A queue that was running goes on by itself when the chat provably kept its conversation
    (`session/load`, `AcpService.ContextRestoredOf`; a resumed CLI; a CLI that came across the upgrade).
  - It waits with "N prompts waiting", the reason and **Continue** when it had been stopped or paused
    (Stop, a failed turn, a permission prompt: the reason is kept), when the agent started a fresh
    conversation, when a prompt may already have been sent, and when the server can't tell.
  - What decides it is on disk. The queue file's header has `queueState`: `running`, or the reason it
    waits; a file without it is from a server that did not record it, so nobody can tell. When a save
    fails, an empty file `<hash>.unsure` is made beside each queue file that is now behind (it can list a
    prompt sent with "Send anyway"); it goes with the next save that works, and a queue read back with it
    waits. The queue file's age is no sign: a running turn's transcript is always newer.
  - Pauses about the agent (it is not running, in a terminal, starting again) are not recorded, nor is
    what ends because the daemon takes its agents down (`PauseIfAny`, `SaveBeforeStop`).
    A turn whose agent ended is `exited`, not `failed`, on both surfaces: it stops nothing.
  - Limit: if nothing at all can be written, neither file nor mark, and the daemon then ends, the old file
    is believed.
- **Limits**: 50 items and 100 000 characters per item.

**Shipped (D2b, `/claude`).** The same `ChatQueueService`, a second adapter, the same chips.
- **Adapter**: `ClaudeChatQueueAgent` (`ChatQueue/`), over a pipes `ManagedProcess` that runs `claude`.
  The daemon builds the stream-json user line itself and writes it through `TerminalInputWriter`
  (`InputPolicy.ChatQueue`) as a turn start, so the B11 turn count is the one that tracks it. Dispatch
  needs no window. The process's facts come from two observers set before its read loop starts:
  `TurnObserved` (every `process.turn` announcement) and `StreamWatcher` (`ClaudeStreamFacts`, which
  reads only a line's top-level fields plus one level into `request` / `response`).
- **Turn ends**: the stream-json `result` judges the turn through the existing tracking. A normal end
  drains one item; an error result pauses (Failed); an exit pauses (Exited).
- **Interrupt & send** writes the same `control_request` `interrupt` the Stop button writes. **Deviation**:
  a turn the daemon or the user asked to interrupt counts as `cancelled` whatever its `result` says,
  because the CLI may report an interrupted turn as an error. An exit stays an exit. The 15 s timeout
  pause is unchanged.
- **Stop**: the daemon reads the window's own `process.input` before writing it, so an `interrupt` in it
  pauses the queue (Stopped). /claude has no separate abort RPC, so this is the only place to learn of it.
- **Permission and questions**: `can_use_tool` covers both a permission and `AskUserQuestion`.
  **Deviation**: one pauses the queue only if it is still unanswered after a 2 s grace
  (`ClaudeChatQueueAgent.PermissionGrace`). The window auto-approves some prompts itself according to its
  permission mode, within milliseconds, and the daemon cannot tell those from the user's. A prompt
  answered (`control_response` on stdin), withdrawn (`control_cancel_request`) or ended with its turn is
  no longer pending; Claude cannot end a turn while one is open.
- **RPC**: `process.queue {processId, op, text?, itemId?}`, on the process's ordering key (the
  `Process` group in `DispatchOrdering`, beside `process.input`). It has the same ops as `acp.queue`,
  passes the holder check like `process.input`, and also accepts the id of a recovered chat's kept queue
  (edit or discard it before a restart). The GUI relays it as `process:queue`; the daemon's refusal
  text, composed for the user, passes through.
- **Notifications**: unjournaled `process.queue {processId, queue, sent?}` to the holder and every window,
  on the process's ordered notification chain, so `sent` arrives before the turn it began. The queue
  rides the `process.attach` reply, and the `process.transcript` reply of a recovered chat.
  `process.spawn` answers `queues: true` for a /claude chat.
- **Storage**: the same `queue` kind, keyed by process id. The header's `command` names the surface
  (`acp` / `claude`), so each handler reads back only its own files; a file without it is ACP's.
- **Restarts**: `process.spawn {adoptQueueOf}` takes over a recovered chat's queue once the new CLI is
  up: its first answer to a control request (the window's `initialize`), or its `system/init`. The CLI
  sends no init before its first prompt (measured with 2.1.354 to 2.1.357), and the queue may hold that
  prompt; one that refuses its `--resume` id answers nothing and exits. The queue drains when the CLI was
  resumed (an init that comes first must name the `--resume` id) and the queue was running (the rule above), and
  otherwise waits. The window's close of the superseded chat, which follows, does not forget a queue an adoption is about to take. A /claude chat carried across
  a live upgrade (the PTY host) had no restart, so its queue goes on by the same rule (`ContinueAfterHandoverAsync`), once the new daemon serves.
- **Frontend**: one store for both adapters (`chat-queue-state.svelte.ts`; `sendQueueOp` takes an ACP or
  a process target). `ClaudeChat.svelte` renders the same `ChatQueue.svelte`. **The ring count** is a
  "N queued" badge beside the chat's title, given by both adapters (`AiChat` `queuedCount`). It was
  missing from D2a.
- **Tests**: `ClaudeChatQueueAgentTests` (facts, drain, pauses, adoption against a fake pipe);
  `ClaudeChatQueueIntegrationTests` (an in-process daemon running `mock-claude.js` behind a `claude`
  wrapper: drain after a result, interrupt and send, a failed turn pauses, draining while detached,
  restored paused after a restart and adopted by a proven `--resume`); `chat-queue-state.test.ts`;
  `ClaudeChat.mounted.test.ts`; `tests/playwright/tests/claude-queue.spec.ts`. The mock CLI gained
  `/slow <ms>` and `/fail`.

**Threads (`/claude`).** A waiting prompt can leave the queue for a thread of its own: the ops `thread`,
`threadUndo`, `threadBack` and `threadHide`, the item state `moving`, and `threads` beside the items on the
wire. `keepHere` takes away the mark `suggested` that the judge put on a waiting prompt. A prompt marked `moving` was never sent, so a restart puts it back in its place. The contract is in
[chat-threads.md](chat-threads.md) §4.

### 6.2 Upgrades: classify, defer, come back ready (D3 decided)

**A. Classify each chat** (`LiveUpgradePolicy`, stamped on the preview). The first matching class applies:

| # | Class | Upgrade |
|---|---|---|
| 1 | moves (`/claude` in the PTY host; later ACP if D11) | silent, even mid-turn |
| 2 | working or waiting, and does not move | defer (C) |
| 3 | idle, with a recorded resume identity (`/claude` `session_id`; ACP agent session id with `loadSession` advertised) | silent, come back ready (B) |
| 4 | idle, no resume identity (ACP without `loadSession`; `/claude` before its init message) | ask: "starts a fresh conversation; transcript kept" |
| 5 | non-empty queue | the class of the chat, with the queue held (§6.1) |

**B. Ready, not read-only.**
- A class-3 chat comes back `ready` and loads lazily, on its first attach or prompt, with no continuation
  prompt.
- Eligibility is not success. If the load fails, the chat says so (D) and its queue pauses.
- This extends `ShutdownLedger.cs:340-369`.

**C. Defer instead of asking.**
- When everything cut is class 2, the daemon runs the upgrade at the first moment none is working or
  waiting, holding queues at turn end.
- The host tag reads "Upgrade pending: waiting for 1 chat", with an "Upgrade now" override.
- Impact is checked again just before handover.
- After 30 minutes it asks. A waiting chat's question then says the pending permission will be lost and
  the agent will have to ask again.

**D. Honest resume.**
- Every resume records `contextRestored: true|false`.
- A permanent divider marks a chat that started fresh.

**E. Auto-continue applies only to class 2 chats the user chose to cut** ("Upgrade now", or after the
timeout).
- After a verified load, the daemon sends the fixed continuation prompt. It never sends it after a fresh
  fallback.
- Idle chats never receive it.
- Crash recovery stays a click.
- Reuse the unmerged `feat/auto-continue-*` branches only where they meet these rules. Whether it is on by
  default is D12.

### 6.3 A place, with git state, for every chat (D6 decided)

**What is shown is the agent's known workspace, the cwd it was started in.**
- For ACP, that is the cwd the daemon sends in `session/new` and `session/load`, which it already holds.
- For `/claude`, it is the process cwd, which follows Claude's own `/cd`.
- A process cwd is not taken as proof of where tools ran.

**Delivery**
- On `process.activity` under the chat's process id, and on `acp.attached` and the `/claude` attach.
- For ACP before the process record lands (P1), the daemon publishes the journaled session cwd under the
  chat's id. So phase 1 needs no `ManagedProcess` change and no `CwdOf(pid)` guess.
- The wire adds `isLinkedWorktree` and `detached`. The frontend's `project:identify` guess for agents is
  deleted.

**Git summary: `{dirty, untracked, ahead, behind}`**
- It uses `GitWorktreeOps`' parse, cached per worktree root and computed only for visible roots.
- It refreshes at turn end, on `sm.complete`, on attach and on a slow timer, never on the 1 s tick.
- Each run has a time budget, there is a per-host off switch, and there is no fetch.
- Unknown is shown as "–", never as clean.

**Display**
- One chip on the header, rail, dock, tile and Inbox: "project · branch ●3 ↑2 ↓1", or the folder outside
  a repo.
- Worktree and detached badges.
- A menu with terminal here, git panel and open folder.

**Choosing the cwd at start**
- `/acp --cwd <path> [agent]`, `/claude --cwd <path>` and `bctl chat open --cwd`.
- An editable chip before the first prompt.
- The default stays the owning session's live cwd.
- "New worktree task…" is P2 and reuses Tasks (`stores/tasks.svelte.ts`).

**Shipped (feat/chat-place)**
- The daemon's `ChatPlaces` (`SessionServer/ChatPlaces.cs`) is the one reader for both adapters. Wire:
  `place: {cwd, root?, project?, projectKey?, folder?, branch?, isLinkedWorktree, detached, git?: {dirty,
  untracked, ahead?, behind?}}`. Repository facts come from `RepoIdentityResolver` (file reads). The git summary
  is `git --no-optional-locks status --porcelain=v2 --branch` in the working tree's root, parsed by
  `GitWorktreeOps.ParseStatusCounts` (the worktree status uses the same parse). One run per root at a time,
  reused for 2 s, a 1.5 s budget, no fetch. `git: null` is unknown; `ahead`/`behind` null means no upstream.
  `BEAGLE_CHAT_GIT=off` turns the git half off on a host.
- ACP: `acp.created` and `acp.attached` carry the place as it stands (no git run on the reply path). A background
  read follows them and every `SessionIdle`, and pushes `acp.placeChanged` when the place changed. The push is
  journaled like every gated notification; `acp.attached` restates the current place after a replay.
  `acp.place {sessionId}` reads now.
- `/claude`: the pipes process's live cwd (`CurrentCwdOf`, so it follows `/cd`). The `process.spawn` and
  `process.attach` replies carry it, a turn's end (`ManagedProcess.TurnEnded`) re-reads, and the holder is
  pushed `process.placeChanged`. `process.place {processId}` reads now. A PTY carries no place.
- Reads happen only for a chat some client holds. Both requests are `Unordered` in `DispatchOrdering`.
- Frontend: `stores/chat-places.svelte.ts` keeps the last place per chat daemon id. `ChatPlaceChip.svelte`
  renders it on the shared `AiChat` header. Its menu offers Terminal here (at the place's cwd), Git panel
  (`gitStatus` widget panel on the root), Open folder (viewer folder listing) and Refresh. Dock cards show the
  compact chip. `processWhere` uses the daemon's place for agents, so rail rows and pane titles take its branch
  instead of asking `project:identify`.
- `/acp --cwd <path> [agent]`, `/claude --cwd <path> [prompt]` and `bctl chat open --cwd`. The typed path is
  resolved by the host (`process:resolve-path`: `~`, relative to the session's directory) before the chat opens.

**Deviations**
- Providers do not pass `place`. `AiChat` reads it from the store by `session.sessionId`, so `AcpChat` and
  `ClaudeChat` are unchanged.
- No slow timer and no `sm.complete` refresh yet. Refreshes happen at turn end, on attach and on request.
- `project:identify` is not deleted. The Projects lens (`projects.svelte.ts`) still identifies agent launch paths
  through it. Agents with a daemon place no longer need it for the dock, rail rows or titles.
- Not done: the Inbox and tile chip, the rail row chip (rows show the branch only), the editable start chip,
  and the `process.activity` delivery for ACP before its process record exists.

## 7. Phased plan

**Phase 1 (P0): stop blocking the user**
- Items: §6.1, §6.2 A–E, §6.3, tool calls folded into one line and back-and-forth transcripts for both
  adapters (§4.6, 1–2), the `/acp` agent picker with registry entries for copilot, agy, codex and cursor, sign-in
  detection, and starting the `/claude` PTY-host soak.
- Exit:
  - A prompt typed mid-turn runs after the turn and survives a reload and an upgrade, for `/acp` and
    `/claude`.
  - An upgrade with idle class-3 chats shows only the host tag. A class-4 chat still asks.
  - An upgrade requested mid-turn runs after the turn.
  - Every chat shows project · branch · git state.
  - Bare `/acp` in a project starts its last agent with one Enter.
  - A logged-out agent says what to run.
  - A turn with 20 tool calls reads as one fold line and the answer, on the GUI and `/m/`. A failure or a
    prompt stays visible.

**Phase 2 (P1): an ACP agent is a BeagleTerm citizen**
- Items: ACP environment, token and `bctl mcp`; the ACP process record; ACP modes; the terminal
  fallback; sign-in through a terminal; `/claude` launch flags; `/claude` through the PTY host on WSL/SSH.
- Exit:
  - An `/acp agy` agent posts a notice and asks a question in the window.
  - A logged-out Copilot signs in without leaving BeagleTerm.
  - `/claude` hands off to a terminal for `/rewind` and comes back.
  - A WSL `/claude` keeps its turn across an upgrade.

**Phase 3 (P1): what it did, and what you can send**
- Items: diffs and one tool timeline (`/claude` first); daemon turn cards, plan progress against estimates,
  and derived highlights (§4.6, 3, 5; progress bar from 4); Cursor's extension methods; `@` and images; `/claude` "Always allow"; phone
  read-only chats; picker install state.
- Exit:
  - An edit shows as a diff in both adapters, and a screenshot can be pasted into both.
  - A chat can be read from the phone, with its turn cards and highlights.
  - Every turn that did work ends with a card whose ± is net against the turn's baseline.

**Phase 4 (P2): depth and spikes**
- Items: everything in §5 P2.

## 8. Decisions

**Answered by the user on 2026-12-12** (all as recommended)

| # | Decision | Answer |
|---|---|---|
| D1 | Which "update" | Both, upgrades first |
| D2 | Enter mid-turn | Enter queues; Ctrl+Enter interrupts and sends |
| D3 | Upgrades with chats open | Silent for idle resumable chats; wait for working ones; ask only when context would be lost |
| D4 | `/pilot` transport | **Withdrawn**: the SDK is removed and Copilot runs through `/acp` (user's direction) |
| D5 | PTY host off Windows | Pipes processes (`/claude`) after a soak, then on by default |
| D6 | Git on places | Yes: visible repos, time budget, off switch |
| D7 | ACP agents get BeagleTerm's environment, token and `bctl mcp` | Yes, the same as `/claude` and terminals, without `auto` secrets. **Shipped**, see below |
| D8 | Fallback for what a chat cannot do | `/claude` hands over to a terminal and back. ACP gets a plain terminal beside the chat, and a per-agent handover once tested |
| D9 | Sign-in when an agent is logged out | Detect it and say what to run (P0), then a login terminal beside the chat (P1) |
| D10 | How bare `/acp` picks an agent | `BEAGLE_ACP_COMMAND` if set, else a picker with this project's last agent preselected. `/acp <name>` skips the picker. **Shipped (D10):** see the note under §4.1 |
| D11 | Moving ACP agents across upgrades | Decide after the `/claude` soak and an ACP spike |
| D12 | Auto-continue after the user cuts a working chat | On, only after a verified load, with a setting to turn it off |
| D13 | Where the highlights live | A strip pinned at the top of the chat, collapsed to one line, and on the phone (rail and carousel later) |
| D14 | May highlights ever use a model call | No model call by default: derived facts plus what the agent posts; an opt-in "ask for a recap" button, labelled as a recap |
| D15 | Time estimates | P2, only from this agent's history in this project, as a range with its sample, after 10 steps |
| D16 | Default fold density | Compact: one line per turn; failures, prompts and the live latest call always shown; a density setting at P2 |
| D17 | Where a turn's answer sits | After the work fold, in the order it happened: message, work, answer, card |

All decisions are answered.

**Shipped (D7).** BeagleTerm's MCP server and the chat's identity came first, with the MCP work
(`docs/features/acp-mcp-servers.md`: `AcpMcpOffer`, `AgentChatCallers`, caller id `acp-<sessionId>`, revoked when
the chat ends). D7 adds the rest of "the same as `/claude` and terminals":

- **The terminal environment, without `auto` secrets.** `AcpAgentEnvironment.Build` calls `PtyEnvironment.Build(autoSecrets:false)`,
  as a `/claude` pipes process gets it. The merge is `AcpConnection.ComposeEnvironment`: the process environment (which
  replaces what the daemon inherited), then the registry's `AcpAgentDefinition.Environment`, then the identity.
  `CLAUDECODE` and `CLAUDE_CODE_ENTRYPOINT` are still cleared.
- **The chat's identity in the agent's own environment.** When the chat has an identity (it was offered BeagleTerm's
  server), its `BEAGLE_PROCESS_ID` (the caller id) and `BEAGLE_PROCESS_TOKEN` are set on the agent too, so a
  `bctl` the agent runs from its own shell acts as the chat. The token is read from the live chat caller, never
  minted here; a chat with BeagleTerm's tools switched off has no identity and acts as nobody.
  - `acp.created` and `acp.list` carry it as `processId`.
  - A question the chat posted counts it as live (`AnswerDelivery.IsLive`) while the chat runs.
  - The agent's stdout and stderr, and the daemon's ACP log, are redacted with `ProcessTokens.Redact` before the
    chat, the transcript or the log sees them.
- **`SkipBeagleMcp`** on a registry entry leaves BeagleTerm's server out for an agent whose own config already
  registers it. "Already registers beagleterm" is a **registry flag, not detection**. Each CLI keeps its MCP config
  elsewhere, in several scopes (`CODEX_HOME`, JSONC, project trust), and agy's and Cursor's are not documented. No
  built-in sets the flag.

Not in D7:

- **The GUI's no-bridge `LocalAcpChannel`.** It has no daemon to prove an identity to, so it launches as before.
  The hook is `AcpService.LaunchEnvironment`, and only the daemon sets it.
- **Surfaces and terminal-scoped calls.** They resolve a `ManagedProcess` and so answer `no-identity` for an ACP
  chat; that is the §4.1 P1 "process record" row.
- **The session manager's own variables** (`ps.setEnvVar`). `acp.create` names no session manager, so they are
  not laid over the agent's environment.

**Shipped (D9, P0): a signed-out agent says what to run**

- *Detection is the daemon's* (`AcpSignIn`, `BeagleTerm.Core/Acp/AcpSignIn.cs`). Three cases: ACP's
  auth-required error (JSON-RPC `-32000`, or an agent error whose text says so), a refused `authenticate`,
  and an agent that listed `authMethods` at initialize and then refused `session/new`. `AcpConnection`
  now raises the agent's errors as `AcpRpcErrorException` with the code. The message keeps its
  `ACP error:` prefix.
- *Signed out is a state, not a failed create.* The agent is alive and initialized; the session is
  committed, `acp.created` goes out, then `acp.signedOut {sessionId, reason, agentId, agentName,
  loginCommand, methods, message}`. It is gated and journaled like every notification, so a reattach
  replays the card. A prompt is refused with the card's text (`AcpSignedOutException`, user-facing),
  and the initial prompt is held for Retry. A turn that fails auth-required mid-session raises the same state.
- *The registry names the login* (`AcpAgentDefinition.LoginCommand`, additive). Verified against vendor
  docs: copilot `copilot login`, agy `agy` (first run signs in; there is no `agy login`), opencode
  `opencode auth login`, cursor `agent login`. Codex is unverified and left null: codex-acp signs in through
  `authenticate`, and nothing says it reads `codex login`. The card then lists the agent's own
  `authMethods`. Every text comes from the registry and the agent's method names, never an exception.
- *The chat renders it* (`AcpSignInCard`): "<Agent> is signed out. Run `<cmd>` in a terminal, then
  Retry", with Copy and Retry. Retry re-creates the session through the overlay's restart, keeping the
  agent, directory and prompt; the signed-out session is retired once the new one exists. The ring
  reads needs-input.
- *Seam for P1:* the login terminal runs `loginCommand` from the same payload, and Retry is the call it
  makes when that terminal exits.
- Tests: `BeagleTerm.Tests.AgentSignIn` (recognition, registry, wire, and an integration flow against
  `mock-acp.js --auth-required [--signed-in-file f] [--auth-error-code n]`), vitest for the card and the
  chat, and `tests/playwright/tests/acp-signin.spec.ts`.

## 9. Competitors as they ship today (dated sources)

| Feature | Claude Code | Copilot CLI | Cursor | Zed agent panel | Warp | herdr | Rex |
|---|---|---|---|---|---|---|---|
| Queue mid-turn | Y | Y | Y | Y (default) | Y | n/a | n/a |
| Send now / steer | partial | Y | Y | Send Now; Steer only for Zed's own agent | Y | n/a | n/a |
| Rewind | Y | Y | partial | N | — | n/a | n/a |
| Worktree per chat | Y | Y | Y | Y | — | N | — |
| Session resume | Y | Y | Y | partial | — | partial | partial |
| `@` / images | Y / Y | Y / Y | — | Y / Y | — | n/a | n/a |
| Diff review | Y | Y | — | Y | — | N | N |
| Mobile | Y | partial | Y | N | — | SSH | Y |

Legend: Y = yes · partial = partial or unverified · N = no · — = no evidence · n/a = not an agent chat.

**Conversation shape (§4.6)**

| | Claude Code Desktop | Cursor | Codex | T3 Code |
|---|---|---|---|---|
| Tool calls collapse by default | Y: Normal view, Ctrl+O | Y: Compact / Balanced / Detailed (3.4, 2026-05-13) | partial | Y: "N tool calls" groups (PR #1345, #3022) |
| Settled turn folds | — | — | — | Y: "Worked for 30s" |
| Per-turn change card with ± | Y: Changes card | — | `/diff` (0.174.0, 2026-12-04) | — |
| Questions kept out of folds | — | — | — | Y (PR #4506) |
| Progress against an estimate | N | N | N | N |
| Summary of work to date | Recap, written by a model | — | activity summaries (July 2026) | — |

**Steer versus queue in Copilot CLI**
- In the TUI, Enter steers and Ctrl+Q queues (1.0.120, 2026-12-03).
- Over ACP, clients can send follow-ups mid-turn (1.0.125, 2026-12-11).

**Sources**
- **Claude Code:** code.claude.com docs and what's-new digests (2026), read 2026-12-12.
- **Copilot CLI:** github/copilot-cli `changelog.md`, 1.0.115–1.0.125.
- **Cursor:** docs/agent and the 3.2 changelog (2026-04-24).
- **Zed:** zed.dev/docs/ai/agent-panel, read 2026-12-12. Steer is "unavailable for external agents".
- **Warp:** docs.warp.dev prompt-queueing, read 2026-12-12.
- **herdr:** github.com/herdrdev/herdr; Thoughtworks Radar, 2026-11-04.
- **Rex** (Superlogical): GA 2026-12-03, from secondary sources.
- **Antigravity ACP:** t3.codes/docs/providers-antigravity; pingdotgg/t3code PR #9348.

## 10. Council record

### Round 1

Proposals, then a scored cross-critique. Weighted medians: fable 8.9, opus 8.2, astra 7.9, neon 7.4,
glm 6.5.

**Consensus**
- both readings of "update";
- a daemon queue;
- no fake steer;
- a daemon place;
- no checkpoints of our own.

**Settled**
- Idle chats upgrade silently only when they can resume. The user chose this (D3).
- Working chats wait for their turn rather than being cut silently.
- No SDK-held queue.

### Revision after the user's direction

**Withdrawn**
- the `/pilot` `WorkingDirectory` and `SetModelAsync` fixes;
- the SDK trial;
- `ListSessionsAsync` history;
- every `copilot.*` item;
- the shortcut commands;
- Gemini CLI as a target.

**Added**
- the parity matrices;
- the `/acp` agent picker;
- the ACP environment and `mcpServers` gap;
- the terminal fallback.

**Corrected**
- agy has an official ACP agent;
- opencode is in the comparison set.

### Round 2: one critique round on the revision, same members

Weighted medians:

| Member | Score |
|---|---|
| glm | 8.45 |
| opus | 7.55 |
| astra | 7.45 |
| fable | 7.35 |
| neon | 7.30 |
| **median** | **7.45** |

Rubric weights: accuracy 2, pain fit 2, parity fit 2, architecture fit 1.5, effort vs impact 1.5,
originality 1.

**Fixed because of it**
- **Queue and upgrade ordering.** A pending upgrade holds the queue. The queue gets a state machine and
  stable ids, and lives in its own file. `/claude` dispatch is daemon-built.
- **Upgrade classes.** They now have a precedence ("moves" wins). Eligibility is no longer success. A
  waiting chat at timeout says what it loses.
- **Auto-continue** is limited to chats the user chose to cut (D12).
- **ACP place** uses the session cwd the daemon holds, not `CwdOf(pid)`.
- **The git summary** moved to P0. D6 is decided, and it is half of pain point 2.
- **`--cwd`** moved to P0. The worktree task moved to P2.
- **`CLAUDE_CODE_PLUGIN_DIRS`** is stated as Claude-only, so MCP is the channel for the other agents. The
  MCP entry carries the token.
- **Registry entries** for copilot and agy are phase-1 work, verified per agent, rather than assumed from
  the cull PR. Login commands are recorded only after verification.
- **Sign-in detection** moved to P0. ACP modes and the `/claude` terminal fallback moved to P1. Answering
  permissions from the phone moved to P2.
- **New parity rows:**
  - launch flags;
  - rewind;
  - prompt history and edit;
  - `!` shell;
  - plan and todo;
  - thinking;
  - subagents;
  - context management;
  - attention and messaging;
  - structured questions;
  - errors and stderr;
  - session history.
- **Consistency fixes:**
  - priority labels made consistent across sections;
  - line ranges unified;
  - Claude Code's images cell corrected;
  - `/claude` resume corrected to ◐;
  - the Copilot steer versions separated.
- **Cut:**
  - daemon-invented "Allow for this chat";
  - the "Review writes" gate;
  - search, export and the Chats list;
  - ACP `terminal/*` and the live move, both demoted to spikes.

**Not adopted**
- **"Never" for an ACP live move (neon).** Kept as a decision after a spike (D11), because three members
  want it eventually.
- **ACP live move to phase 3 (glm).** Gated on the soak instead.

### Round 3: a scoped critique of §4.6 and D13–D16 (same members)

| Member | Accuracy | User fit | Architecture | Honesty | Effort/impact | Originality | Overall |
|---|---|---|---|---|---|---|---|
| glm | 8 | 9 | 9 | 9 | 8 | 7 | 8.0 |
| opus | 8 | 7 | 8 | 8 | 7 | 7 | 7.5 |
| astra | 6 | 8 | 8 | 6 | 7 | 7 | 7.0 |
| neon | 6 | 7 | 7 | 8 | 6 | 6 | 6.7 |
| fable | 6 | 7 | 7 | 7 | 7 | 6 | 6.7 |

Median 7.0. The draft was then revised, and the section above is the revision.

**Raised by three or more members, all fixed:**
- The fold unit contradicted itself: per run of calls in one place, per turn in another. It is now one fold
  per turn.
- The order put the answer before the work it reports. The order is now chronological, and D17 asks the
  user.
- A P0 fold built only from a P1 turn-end card. The daemon now emits live `chat.turn` events at P0.
- ± counted churn, not change, with no baseline. Counts are now net against a turn-start baseline. Files
  the agent did not name are listed apart. A Claude Write shows "±?".
- "Tests went from failing to passing" with no per-test identity. This now uses exit status only.
- The estimate could not be computed from the card. Step transitions are now recorded with `needs-input`
  time left out, shown as a range, at P2.
- Turn cards stored in the pipes ring would corrupt its replay. They now have their own `turns` kind.

**Raised by one or two members, adopted:**
- interim prose that is a finding stays in front;
- stopped and failed turns get a card;
- subagent nesting;
- rebuilding cards for older chats;
- regressions in the highlights;
- no duplicate of the stats strip;
- commits and PRs from confirmed outcomes;
- one adapter mapper;
- Claude's Task* tools as a plan source;
- the frontend reduction deleted;
- visual bars;
- the highlights strip collapsed by default;
- rail and carousel placement moved to P2.

**Cuts:**
- the agent-published estimate slot (no agent publishes one);
- the per-project test-runner registry (a built-in list for now).

**Verified while revising:**
- The daemon types ACP tools by title, `rawInput` and status only (`AcpService.cs:813-825`).
- Nothing parses TodoWrite. Both are now stated as new work.
