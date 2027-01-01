---
title: Claude Code notifications and the agent Inbox
description: Get a notification when Claude Code or another coding agent needs input. Its ring changes, its desktop tab lights up, and the question waits in the Inbox.
head:
  - tag: title
    content: Claude Code notifications when it needs input | BeagleTerm
---

The Inbox is in beta and may still change.

When Claude Code or another coding agent needs input or finishes a turn, BeagleTerm's agent notifications put the item in the Inbox in the left sidebar. Press `Ctrl+Alt+J` to jump to the next item that needs you.

The agent's activity ring changes too. Its desktop tab lights up when you are on another tab or the window lacks focus. When the window lacks focus, you also get an OS notification. Terminals and agents on local, WSL, and SSH hosts all report one of the same five states.

## The five states and their order

When more than one state applies to an agent chat, docked terminal, or recognised agent CLI, the one highest in this table wins:

| Priority | State | Label | Meaning |
| --- | --- | --- | --- |
| 1 | `disconnected` | Disconnected | BeagleTerm has lost its connection to the host. Work on the host keeps running; the state updates when the connection returns. |
| 2 | `needs-input` | Needs you | Blocked on a permission prompt, question, confirmation, or console prompt. |
| 3 | `stalled` | Quiet | Work is in flight, with no new output for more than 20 seconds. |
| 4 | `working` | Working | A turn or command is in flight and producing output. |
| 5 | `ready` | Idle | Connected and idle. For an agent, the turn has ended and it is waiting for your next prompt. |

`disconnected` outranks everything, and `needs-input` outranks `working`, so a turn waiting on an approval prompt never hides behind a spinner.

`stalled` measures silence since the last output, not total turn duration, so a slow agent that keeps writing stays `working`. A dock card shows it as "quiet" with the time.

## Where notifications and attention show

The same session-server state drives six places:

- **The dock.** Backgrounded cards show their state ring, status line, progress bar when reported, and a marker button when the process has an open question or interview.
- **Messages.** An envelope with a count marks a terminal whose agent has messages it has not read, from another agent or from BeagleTerm itself. It shows wherever the terminal does: its dock card or icon, its sidebar row, its pane title, and its card on the phone. Select it to see who sent each message and what it says. Looking does not mark them read; the mark goes when the agent reads them.
- **Desktop tabs and OS notifications.** A process that needs you lights its desktop tab when another tab is active or the window lacks focus. If the window lacks focus, you also get an OS notification, and on Windows the taskbar button flashes. To hear a chime whenever a tab lights, turn on **Sound when something needs you** in Settings (off by default).
- **The count of what needs you.** While any question, interview, permission prompt, host request, or terminal waiting at a prompt is open on any host, the status bar shows how many are open. Hover over it to see each one; click it to go to the next one waiting, oldest first.
- **The question panel.** A question opens in the question panel beside your terminals or in a **Questions** dialog, and clicking the count in the status bar takes you to it. In the next beta, a new question opens the panel by itself unless the window is so narrow that it would cover the terminals. It never takes the keyboard, so you can go on typing.
- **The Inbox.** The Inbox in the left sidebar groups live work into these sections:
  - **Needs you:** everything that waits for you on any connected host, longest waiting first: questions, permission prompts, consent requests, and (in the next beta) questions in a plan and terminals on desktops you have closed. In the next beta, the number on the Inbox tab, the status bar, the question panel, the Projects pages and `Ctrl+Alt+J` all go by this list. A chat permission prompt is listed with **Open the chat**, which takes you to the chat panel to answer it. The **X** on a card puts it away without an answer: what asked keeps waiting. In the next beta, a question in a plan, or a terminal on a desktop you have closed, is hidden in this window only: a line below the list says how many are hidden and still open, with **Show again**. Asked anew, it shows by itself.
  - **To review:** finished turns, unread notices, and messages that want something done but ask you nothing. In the next beta, **Dismiss all 15** removes the listed notices that only want to be read, in one press; the number says how many. Questions, permission prompts, sign-ins, and anything else that waits for you stay, and so does a notice that arrives after the press. For five seconds **Undo** (or `Ctrl+Z` outside a text field) brings them all back; after that they are deleted on their hosts. If a host is not connected, its notices stay, and BeagleTerm says so.
  - **Working:** work in flight.
  - **No status:** agents that have not said whether they are working or done.
  - **Ignored:** terminals whose requests for attention you have muted. You can turn notifications for them back on here.

  When nothing needs you and nothing ended unseen, it shows **Inbox zero**.

<!-- SCREENSHOT: inbox-question-card.png | Left rail showing Inbox with Needs you cards and a PostCard open in the question panel on the right, 1440x900, one agent question with recommended option and one working terminal -->

<!-- SCREENSHOT: dock-needs-input.png | Right dock rail expanded with one card in needs-input state and one working card showing a terminal miniature, 1440x900 -->

## Questions as cards and interviews

An agent running with the [agent plugin](../agents/plugin/) can post directly to the window instead of printing questions into scrollback:

- **Notices and option cards.** An agent posts a status update, a finished report, or a single decision with options. The card opens in the question panel and marks the agent's recommended choice. Your selection goes back to the owning terminal, whichever tab has focus.
- **Pages.** An agent's HTML page opens in the file viewer. In the next beta, an agent can attach a report or a design page to a notice or a question. You read it in the panel, with the question beside or below it, and on the phone it opens over the whole screen.
- **One panel, one list.** Each desktop shows one notice at a time in its own panel. In the next beta, questions, interviews, and pages from every terminal and host are in one panel: the list on top, the one you chose below it.
- **Interviews.** When an agent needs several decisions before starting, it opens a thread with one card per decision (choices, yes/no, sliders, rankings, side-by-side mockups, or a sketch) and finishes with a summary you confirm or correct.
- **The panel fits the window.** With enough width, the question panel sits to the right of your terminals. In a narrow or portrait window it sits above them at full width, so the terminals stay readable; in the next beta, below 640 px it opens as a full sheet over the terminals instead. Drag the edge it shares with the terminals to resize it, or use the arrow keys when that edge has focus; double-click the edge to go back to the default size. BeagleTerm remembers the width and height separately. In the next beta, it remembers the width and the place of a popped-out panel. If you resize the window while answering, the panel moves and keeps what you typed.
- **Pop it out.** In the next beta, **Pop out** puts the panel over the window. Drag it by its top, or resize it at any edge or corner, with the mouse, by touch, or with the arrow keys. It remembers its place and always stays inside the window. **Put back** returns it beside the terminals.
- **Read notices leave the list.** A project's notices list shows what is unread and anything still waiting for your answer. Notices you have read are under **Earlier** at the bottom of the list.
- **Hiding is not dismissing.** Pressing `Esc` or the close button hides the panel. Nothing is sent, the questions stay open, and the agent keeps waiting.
- **Dismiss ends the request.** The **Dismiss** button on a card closes the request, and an agent waiting on it is told you dismissed it.
- **One click puts the panel away.** When you answer or dismiss the last item in the question panel, it shows **All caught up** and closes by itself. If something else is waiting, the panel opens that item instead. The close button (×) and `Esc` always close the whole panel in one press, whatever else is waiting, and send nothing: no notice is dismissed and the rest stay in your Inbox. To move between messages use the **‹ 1 of 3 ›** arrows (or `J` / `K`). **✓ Mark read** in the panel's header, or **Mark read** at the bottom of a notice, marks it read and opens the next one. **Dismiss** (or `D`) removes a notice. **Dismiss all** in a project's notices list removes every listed notice that only wants to be read and leaves the questions. In the next beta, the same button appears above the list in the panel, in **To review** in the Inbox, and in **To review** on the phone, along with **Undo**.

See [Agents in BeagleTerm](../features/agents-in-beagleterm/) for the full list of cards, surfaces, and panels an agent can open. Without the plugin, a program can still post with `bctl notice post` or `bctl ask`, and BeagleTerm still tracks a recognised agent CLI's state from outside.

## Answer once, cleared everywhere

You can keep more than one desktop window open and pair a phone through [Phone access](../features/phone-access/). The session server keeps one record of each pending item, so answering on one client clears it on every other client:

| Item | How it settles |
| --- | --- |
| Notices, option cards, interviews, and forms | First answer wins; the record notes whether it was answered on `desktop` or `web`. |
| Consent prompts (allowing another client on a held terminal) | Settled once by a local window or a WebAuthn-verified phone; removed from every client. |
| Console prompts (`Read-Host`, choices, `-Confirm`) | After 15 seconds the prompt also appears as a host notice. The first answer from any window closes it everywhere. A paired phone can answer only if you gave it the **Full terminal** permission. |
| A terminal waiting on input, or a finished turn | Clears across every window as soon as input is sent or the agent starts working again. |

Stale cards correct themselves:

- A client that misses an update reloads the host's list.
- Clicking an item already answered elsewhere shows where it settled (`desktop` or `web`) and sends nothing.
- If an agent re-posts a question with new wording while you are reading it, the server rejects your answer to the old text and shows the new text first.

When a phone has received a Web Push notification for a waiting item, the web host sends a clear push as soon as that item settles on any client. Safari on Apple devices requires every push to show a notification, so there the waiting notification is replaced with a silent "Answered elsewhere" notice instead.

### Prompts you answer only where they were raised

Two prompts cannot be answered from an Inbox card:

- **SSH credentials:** answer in the connecting window.
- **Agent chat permissions:** answer `/claude` prompts in the `/claude` chat panel; `/claude` is not reachable from a paired phone. Answer `/acp` prompts in the `/acp` chat panel, or in the chat view on a paired phone if you gave it the **Agent chats** permission. The `needs-input` state still clears everywhere once answered.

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
bctl hooks install claude --dry-run   # preview changes to ~/.claude/settings.json
bctl hooks install claude             # also supports codex and gemini
bctl activity report --state needs-input
```

`bctl hooks install` keeps your existing settings and saves a timestamped `.beagle-bak-*` copy before writing. Add `--project` to install into the current repository instead. It works for `claude` and `gemini` only; `codex` has no per-project config and refuses it. Programs can also emit in-band escape sequences such as `OSC 7501` or `OSC 1337;BeagleState=needs-input|working|idle` over any local, WSL, or SSH session (`idle` shows as `ready`). See [Telling BeagleTerm what your CLI is doing](../../docs/guides/ai-cli-hooks/) and [Background tasks and the dock](../features/background-and-dock/).
