---
paths:
  - "tools/bctl/agent-plugin/**"
  - "tools/bctl/agent_plugin*.go"
  - "tools/bctl/main.go"
  - "src/BeagleTerm.SessionServer/ProgramQuestion/**"
  - "src/BeagleTerm.SessionServer/AgentPluginEnvironment.cs"
  - "src/BeagleTerm.SessionServer/ClaudeRendererEnvironment.cs"
  - "src/BeagleTerm.SessionServer/PtyEnvironment.cs"
  - "src/BeagleTerm.Core/Utilities/CliTool.cs"
---

# Agent plugin, bctl and Claude Code in terminals

**The open Program Question / Edit protocols are a second endpoint, not the daemon's RPC.**
`docs/protocols/program-question.md` and `program-edit.md` are terminal-neutral specs; BeagleTerm implements them in
`SessionServer/ProgramQuestion/`. Each production daemon listens on `pq-<its socket name>` beside its own socket
(a per-user named pipe on Windows; `ProgramQuestionListener`), and every `process.*` terminal gets
`PROGRAM_QUESTION_SOCKET`, its own `PROGRAM_QUESTION_TOKEN` (`ProcessTokens.IssueQuestion` — a different secret from
`BEAGLE_PROCESS_TOKEN`, same redaction, revoked with the process) and `PROGRAM_QUESTION_ASK` (the `program-ask` copy of
bctl). A round IS a post (`PostRound` on `Post.Round`): filed, marked and dismissed by the post store, answered by
the window through `post:answer` (`answers` / `edit`), its protocol state read off the post by `RoundState.Of` — the
one mapping. `ProgramQuestionService` owns only the protocol: token, strict wire (`QuestionRound`), round ids,
key-replace per owner, binding (connection / process with start time), expiry, waits and limits. There is no answer
method on the wire, and the recommendation is never preselected. Clients: `program-ask` / `bctl ask`,
`bctl notice post` and the MCP `notice_post` / `notice_wait` for a plain question (same fallback to a notice),
`bctl edit --wait` (an `$EDITOR`), and `bctl edit --against PATH | --git REV` (a diff offer: `EditDiff`
reads both sides only when the window asks, through `post.roundDiff`, the other path through the same checked open
and a revision with `git show` under hook/fsmonitor/optional-lock switches that change nothing). The window's editor
reports `conflict` when the user ends a round from a save conflict (`FileEditor` `onEndRound`), and the editor's link
to its round (`edit-rounds`) rides in the editor attachment's `payload.round`, so a reload reopens the editor still
answering the round instead of leaving it open with nobody to close it.

**Agent skills have one source: `tools/bctl/agent-plugin/`** — a Claude Code marketplace
holding the `beagleterm` plugin (skills + `bctl mcp`). `bctl` embeds it (`skill`, `plugin
install`, `agents setup` for every agent in `agentCLIs`, `tools/bctl/agent_clis.go`), the repo-root
`.claude-plugin/marketplace.json` points at it, and packages ship it as `agent-plugin/` beside
`bctl` so the daemon can name it in each terminal's `CLAUDE_CODE_PLUGIN_DIRS`
(`AgentPluginEnvironment`; session-only, writes no config, `BEAGLE_AGENT_PLUGIN=off`). Edit the
SKILL.md files, never a Go string; `agent_plugin_test.go` fails on drift or a verb main.go lacks.

**Every other agent gets the tools for one start too, or its user is asked once.** `AgentPluginEnvironment` gives opencode and Qwen
Code a variable, and puts a shim first on PATH (`agent-shim/<agent>/<agent>`, `tools/bctl/cmd/agentshim`) for those that take them only on
their command line (`Shimmed`; the packaging scripts and the shim name the same agents, and a test holds them together). An agent that
reads only its own settings is asked about on a card (`AgentSetupOffer`; `perStart` in `agentCLIs` says which is which). Nothing is
ever written to an agent's settings without that yes, from the local window, or the command typed. An /acp agent gets none of it
(`claudeOnly`): its chat offers the server, and a second one would act as somebody else. The shim names the terminal's variables,
never their values. Table and behaviour: `docs/features/addons.md`, "Agents".

**The CLI is `bctl`; `beaglectl` is a shim for its old name** (`tools/bctl/cmd/beaglectl`): it runs the
`bctl` beside it with the same arguments and exit code, prints one deprecation line a day on stderr and
none for `beaglectl mcp`, and ships next to `bctl` in every package and host payload. Name the tool in
code through `CliTool` (C#) or `cliName` (Go), never a literal; `legacyCLIName` / `CliTool.LegacyName`
exist only so configs an older release wrote are recognised and rewritten to `bctl`. Never write the old
name into anything new. The shim goes once nothing calls `beaglectl`.

**Claude Code runs on its fullscreen renderer in every terminal** (`ClaudeRendererEnvironment`,
beside `AgentPluginEnvironment` in `PtyEnvironment.Build`; session-only, writes no config). Claude
Code has two renderers: classic writes the conversation into the normal screen and its scrollback,
fullscreen (`tui: "fullscreen"`) draws on the alternate screen with its own virtualized history and
takes the mouse wheel. Fullscreen is the one this terminal holds exactly — a reattach paints the
daemon's screen, which is all an alternate-screen program has, while classic history is scrollback
the daemon keeps only `BEAGLE_SCREEN_SCROLLBACK` lines of. Claude Code also turns fullscreen off by
itself on some hosts (Windows over SSH, its boot canary). The daemon sets Claude Code's documented
per-session switch `CLAUDE_CODE_NO_FLICKER` (`1` fullscreen, `0` classic; it outranks the saved
`tui` setting for that process only). The choice is `fullscreen` (default) `| classic | off`, first
match wins: a `CLAUDE_CODE_NO_FLICKER` or `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN` already in the
terminal's environment, or set or unset on the session (the user's, left alone); `BEAGLE_CLAUDE_TUI`
on the daemon or the session; the window's setting (Settings > Shell, `settings.claude.tui`, sent on
`sm.connect` as `claudeTui` and kept on the session manager). Claude Code's "Try the new fullscreen
renderer?" dialog is offered only to a session that started classic with no saved `tui`, so the
default never sees it; nothing suppresses it by variable (its count is `fullscreenUpsellSeenCount` in
`~/.claude.json`, three launches or "Not now"), and we write no config, so `classic` may still see it. So a claude block has no xterm scrollbar by design: its
history is Claude's own (wheel, PgUp/PgDn, Ctrl+O transcript; `[` there writes it to scrollback).
