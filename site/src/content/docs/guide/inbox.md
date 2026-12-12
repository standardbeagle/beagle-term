---
title: Claude Code notifications and the agent Inbox
description: Get a notification when Claude Code or another coding agent needs input. Its ring changes, its desktop tab lights up, and the question waits in the Inbox.
head:
  - tag: title
    content: Claude Code notifications when it needs input | BeagleTerm
---

When Claude Code or another coding agent needs input or finishes a turn, the item waits in the Inbox. Press `Ctrl+Alt+J` to jump to the next item that needs you.

Its activity ring changes too. Its desktop tab lights up if another tab is active, and an OS notification fires if the window lacks focus. Terminals and agents on local, WSL, and SSH hosts all report from the same set of five states.

## The five states and their order

When more than one state applies to an agent chat, docked terminal, or recognised agent CLI, the one highest in this table wins:

| Priority | State | Label | Meaning |
| --- | --- | --- | --- |
| 1 | `disconnected` | Disconnected | The connection or host is down. Nothing happens until it reconnects. |
| 2 | `needs-input` | Waiting for you | Blocked on a permission prompt, question, confirmation, or console prompt. |
| 3 | `stalled` | No output for a while | Work is in flight, with no new output for more than 20 seconds. |
| 4 | `working` | Working | A turn or command is in flight and producing output. |
| 5 | `ready` | Ready | Connected and idle. For an agent, the turn has ended and it is waiting for your next prompt. |

`disconnected` outranks everything, and `needs-input` outranks `working`, so a turn waiting on an approval prompt never hides behind a spinner.

`stalled` measures silence since the last output, not total turn duration, so a slow agent that keeps writing stays `working`. Terminal cards in the dock never report `stalled` because they carry no per-output timestamp; agent chat cards and Inbox rows do.

## Where notifications and attention show

The same session-server state drives four places:

- **The dock.** Backgrounded cards show their state ring, status line, progress bar when reported, and a marker button when the process has an open question or interview.
- **Desktop tabs and OS notifications.** Any process needing you lights its desktop tab when another tab is active or the window lacks focus. While the window lacks focus, BeagleTerm also raises an OS notification (and on Windows flashes the taskbar button). The optional attention chime (**Sound when something needs you** in Settings, off by default) plays whenever a tab lights.
- **The Questions bar.** While any question, interview, permission prompt, host request, or terminal waiting at a prompt is open on any host, a pill at the top of the window shows how many are open and the first one's title. Click it to open the Questions dialog (oldest first, with previous/next controls).
- **The Inbox.** The Inbox in the left sidebar groups live work into **Needs you** (questions, permission prompts, consent requests, host issues), **To review** (finished turns, unread notices), and **Working**. A chat permission prompt is listed with **Open**, which takes you to the chat panel to answer it. Press `Ctrl+Alt+J` to jump to the next item that needs you. When nothing needs you and nothing ended unseen, it shows **Inbox zero**.

<!-- SCREENSHOT: inbox-question-card.png | Left rail showing Inbox with Needs you cards and a PostCard open in the right-hand notice column, 1440x900, one agent question with recommended option and one working terminal -->

<!-- SCREENSHOT: dock-needs-input.png | Right dock rail expanded with one card in needs-input state and one working card showing a terminal miniature, 1440x900 -->

## Questions as cards and interviews

An agent running with the [agent plugin](../agents/plugin/) can post directly to the window instead of printing questions into scrollback:

- **Notices and option cards.** An agent posts a status update, a finished report, or a single decision with options. The card opens in the notice column beside your terminals (or inside the Questions dialog), marks the agent's recommended choice, and sends your selection straight back to the owning terminal regardless of which tab has focus.
- **Interviews.** When an agent needs several decisions before starting, it opens a thread with one card per decision (choices, yes/no, sliders, rankings, side-by-side mockups, or a sketch) and finishes with a summary you confirm or correct.
- **Dismissing is not answering.** Pressing `Esc`, closing the Questions dialog, or leaving a card open means "not now". Nothing is sent and the agent keeps waiting.

See [Agents in BeagleTerm](../features/agents-in-beagleterm/) for the full list of cards, surfaces, and panels an agent can open. Without the plugin, a program can still post with `beaglectl notice post` or `beaglectl ask`, and BeagleTerm still tracks a recognised agent CLI's state from outside.

## Answer once, cleared everywhere

You can keep more than one desktop window open and pair a phone through [Phone access](../features/phone-access/). The session server keeps one record of each pending item, so answering on one client clears it on every other client:

| Item | How it settles |
| --- | --- |
| Notices, option cards, interviews, and forms | First answer wins; the record notes whether it was answered on `desktop` or `web`. |
| Consent prompts (allowing another client on a held terminal) | Settled once by a local window or a WebAuthn-verified phone; removed from every client. |
| Console prompts (`Read-Host`, choices, `-Confirm`) | After 15 seconds the prompt also appears as a host notice. The first answer from any window closes it everywhere. A paired phone can answer only if you gave it the **Full terminal** permission. |
| Terminal waiting on input or finished turn | Clears across every window as soon as input is sent or the agent starts working again. |

A client that misses an update reloads the host's list instead of leaving a stale card open. Clicking an item already answered elsewhere updates the card to show where it settled (`desktop` or `web`) rather than sending a duplicate answer. If an agent re-posts a question with new wording while you are reading it, the server rejects the stale answer and reloads the new text first.

When a phone has received a Web Push notification for a waiting item, the web host sends a clear push as soon as that item settles on any client. On iOS and macOS Safari, where WebKit requires every push to show a notification, the service worker replaces the waiting notification with an "Answered elsewhere" notice under the same tag.

### Prompts you answer only where they were raised

Two prompts cannot be answered from an Inbox card or from another device:

- **SSH credentials:** answer in the connecting window.
- **Agent chat permissions:** answer in the `/claude`, `/pilot`, or `/acp` chat panel. The `needs-input` state still clears everywhere once answered.

## When attention clears

BeagleTerm separates whether an item is **pending** from whether a tab is **lit**:

- Nothing flashes on the tab you are looking at while the window has focus.
- Switching to a lit tab turns its light off.
- If the source is still blocked (a permission prompt or an unanswered question), it stays pending and lights the tab again if you switch away without answering.
- If the source only finished a turn, looking at the tab once retires the alert. Sending a new prompt from any client, including a phone, also clears it on every window.

## Make any CLI report its state

For bare agent CLIs started at a shell prompt, the session server recognises 13 programs (`claude`, `codex`, `gemini`, `opencode`, `copilot`, `kimi`, `goose`, `aider`, `amp`, `crush`, `cursor-agent`, `qwen`, and `agy`) from the process list on Windows and Linux hosts, and detects approval prompts on screen for Claude Code, Codex CLI, and Gemini CLI.

For faster, exact state transitions, or for CLIs without built-in screen rules, install hooks or report state directly:

```bash
beaglectl hooks install claude --dry-run   # preview changes to ~/.claude/settings.json
beaglectl hooks install claude             # also supports codex and gemini
beaglectl activity report --state needs-input
```

`beaglectl hooks install` keeps your existing settings and saves a timestamped `.beagle-bak-*` copy before writing. Add `--project` for a per-repository install (`claude` and `gemini`). Programs can also emit in-band escape sequences such as `OSC 7501` or `OSC 1337;BeagleState=needs-input|working|idle` over any local, WSL, or SSH session (`idle` shows as `ready`). See [Telling BeagleTerm what your CLI is doing](../../docs/guides/ai-cli-hooks/) and [Background tasks and the dock](../features/background-and-dock/).
