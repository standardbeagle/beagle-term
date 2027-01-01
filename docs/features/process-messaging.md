# Process messaging: enumerate and message the daemon's processes

Agents and scripts running in BeagleTerm terminals (Claude Code teammates in panes, other CLIs, people)
can list every process a session-server daemon owns and send each other messages. This works through
the CLI (`bctl msg …`), the fake tmux (`tmux list-panes -a`, `tmux send-message`, `tmux wait-for`)
and MCP tools (`process_list`, `message_send`, `message_read`, `message_ack`).

Scope: the processes of **one daemon** (one host). See the end of this note for how cross-host routing
would work.

## Where it lives

The daemon is the source of truth (`tmux-architecture`). Mailboxes live in the daemon, so they survive
GUI reloads and reconnects. Each message is on disk before its sender is told `delivered: true`, so unread
mail also survives a daemon restart and a silent live upgrade, in order and once ("Mail on disk" below).

| Piece | File |
|---|---|
| Mailbox store (bounded, FIFO, waiters) | `src/BeagleTerm.SessionServer/ProcessMailboxes.cs` |
| Its file: the `inbox` table in `posts.db` | `src/BeagleTerm.SessionServer/MailboxStore.cs` |
| `wait-for` channels | `src/BeagleTerm.SessionServer/WaitChannels.cs` |
| `msg.*` RPCs (directory, send, recv, ack, channels) | `src/BeagleTerm.SessionServer/MessageRpcHandler.cs` |
| GUI forwarding of `process.message` | `src/BeagleTerm/App/Handlers/ProcessHandler.cs` (router map) |
| Unread counts in the window | `src/BeagleTerm.Frontend/src/lib/stores/process-messages.svelte.ts` |
| The mark, and the list it opens | `src/BeagleTerm.Frontend/src/lib/components/marks/` |
| CLI | `tools/bctl/msg.go` |
| tmux extension | `tools/bctl/tmux_msg.go` |
| MCP tools | `tools/bctl/msg_mcp.go` |

The handler reads processes and panes through `ProcessRpcHandler`'s existing internal surface
(`LiveProcesses`, `Panes`, `TryGetOwnerClient`), the same way `OperationRpcHandler` does. It adds no
state to `ProcessRpcHandler`.

## Addresses

A process's **address** is its pane id (`%N`) when it has one: every PTY gets one, and the address
survives `respawn-pane`. A process with no pane (a pipes process such as a `/claude` chat) is addressed
by its process id. The mailbox is keyed by that address.

When you send, `to` can be any of these:

| `to` | Means |
|---|---|
| `%N` | that pane |
| process id (32 hex) | that process (resolved to its address) |
| `@N` | **broadcast** to every live pane in window N except the sender (the team) |
| `*` | **broadcast** to every live process except the sender |
| a name | the one process whose pane title (`select-pane -T`) or process name equals it, ignoring case. If several match, the send is refused with `reason: "ambiguous"` and the candidates. |
| `self` | the terminal the caller's token proves (a tool such as agnt running an agent in its own PTY) |
| `pid:N` | the terminal whose process tree holds OS pid N: the pid itself, or its nearest ancestor that is one of this daemon's terminals |
| `host/target` | `target` (any single form above but `self`, `*`, `@N`) on another host, kept here until a window carries it there (see "Across hosts") |
| an array of the above | the union, without duplicates (a `host/target` must be the only recipient) |

## Wire methods (daemon JSON-RPC, `msg.*`)

The daemon's JSON-RPC methods use `domain.action`. The GUI↔frontend message is `process:message`
(`domain:action`, a past-tense event).

### `msg.directory {}`

Returns `{processes: [row], daemonInstanceId}`. Each row has:

- `processId`, `address`, `paneId?`, `windowId?`
- `kind`: `pty` | `pipes`
- `command`, `name`, `title` (pane title, else the program's OSC title), `cwd?`, `pid?`
- `state`: `needs-input` | `working` | `idle` | `unknown`, and `evidence`. This is the same verdict
  `process.listActivity` gives (`ManagedProcess.CurrentActivity`).
- `lastOutputAt`
- `attached`: a window holds it
- `desktop?: {id, name}`, when the daemon's own desktop store records the process (as a desktop process
  or as an inline attachment)
- `accepts: {mailbox: true, typed}`. `typed` is true only for a PTY that is `idle` or `needs-input`
  right now.
- `unread`: the number of messages waiting in its mailbox

### `msg.send {to?, text, mode?, from?, replyTo?, thread?, interrupt?, submit?, force?, retryOf?, noPing?, whenReady?, timeoutMs?}`

Returns `{messageId, thread, from, results: [{address, processId, delivered, mode, reason?, state?, holderClientId?, waitedForDraftMs?, draftExpired?, queued?, timeoutMs?, enterPresses?, submitted?, waitedMs?, note?}]}`.

`waitedForDraftMs` is present when a typed delivery waited for the user's unfinished line (see
"Draft wait" below); `draftExpired: true` says the draft window ran out and the line was typed in
after the user's unsent text.

- `mode`: `mailbox` (default) or `typed`.
- `from`: the sender's own process id or pane id. A caller in a terminal proves which terminal it is
  with a token BeagleTerm gives that terminal; `bctl` and the MCP server send it. With a token,
  leaving `from` out sends as that terminal. Except for the user's local window, a `from` that names
  another terminal is refused with `reason: "not-you"`, and a `from` with no token is refused with
  `reason: "no-identity"`. Without a
  token or `from`, the sender is anonymous (`client:<clientId>`) and cannot be replied to.
- `replyTo`: a message id. The reply joins that message's thread. If `to` is left out, the reply goes
  to the original sender.
- `thread`: an explicit thread id. It defaults to the replied-to message's thread, else to the new
  message's own id.
- `noPing`: `true` keeps a mailbox message from triggering the idle ping (below). Default: it pings.
- `whenReady`: `true` with `mode: "typed"` holds the line in the daemon until the target is ready, then
  types it ("Typed when ready" below). `timeoutMs` bounds the hold: default 30 minutes, at most 24 hours.
  Not with `interrupt` (`bad-mode`); a `timeoutMs` that is not a positive number is `bad-timeout`.
- `retryOf`: a message id this same client, or this same terminal, sent earlier. The retry reuses that message's id
  and thread. A recipient whose mailbox already had that id is not sent it twice: `delivered: true, duplicate: true`.
  The CLI and the MCP tools do not re-send by themselves when a recipient is held by another client:
  the caller names the holder with `--force` (MCP `force`).

Whole-request errors use `InvalidParams` with a `reason`: `bad-text`, `too-large`, `bad-mode`,
`not-you`, `no-identity`, `no-recipient`, `ambiguous` (`candidates`), `remote-address`,
`too-many-recipients`, `starting`.

**While the daemon takes over the terminals of one that crashed**, some may not have answered yet. They run, so:

- A mailbox message to one whose process id is known is saved and answered as delivered, with a `note`. The terminal gets
  it when it is taken over. If it ended instead, the message is `dropped` and its sender gets a message that says so.
- A recipient the daemon does not know may be one of them, under a name it cannot read yet. The send is refused with
  `starting`, and nothing is sent. So is a `typed` message to one of them, which needs its program. `bctl` and the MCP
  tools ask again by themselves for up to 30 seconds.
- What the user sends is held by the daemon for as long: an answer or a reply to a notice, a press on its button, and text
  typed on a phone. It is given once, to the terminal it was for, when that is taken over. If the terminal ended instead, the
  user is told so; if it is still not there after 30 seconds, the answer is `starting`.

Refusals for one recipient appear in `results[].reason` and do not fail the request:

| `reason` | Means |
|---|---|
| `mailbox-full` | that mailbox already holds the maximum |
| `store-full` | the host holds as many unread messages as it can: nothing accepted is dropped for want of room, so this one is refused |
| `not-saved` | the message could not be written to the daemon's disk (full, read-only); nothing was stored, and `server.log` says why |
| `starting` | `typed` mode to several: this one is still to be taken over |
| `upgrading` | the daemon is handing over to its successor; send again in a few seconds |
| `no-terminal` | `typed` mode, but the target is a pipes process |
| `busy` | `typed` mode, and the target is `working` or `unknown` (`state` says which), with no `interrupt` — also after a draft wait, when the user's own Enter started something |
| `held` | `typed` mode, and another client holds the terminal (`holderClientId`) |
| `exited` | the target exited during delivery |
| `queued` | `whenReady`, and the target was not ready: held, with `queued: true`, `state` and `timeoutMs`. Not a refusal |
| `queue-full` | `whenReady`, and 16 messages already wait for that target (256 across the daemon) |
| `timed-out` | `whenReady`: the target was not `idle` or `needs-input` within `timeoutMs` |
| `draft-present` | `whenReady`: the target was ready, but the user had an unsent line in it until `timeoutMs` ran out |
| `no-input-box` | `whenReady`, in `message.typed`: a dialog stood in the way until `timeoutMs` ran out. The message is in the mailbox |
| `not-submitted` | `whenReady`: typed, but the agent's input box still held the line after every Enter (`enterPresses`) |

### `msg.recv {as, max?, waitMs?, peek?, render?, willAck?, hook?}`

Returns `{address, messages: [...], remaining, context?}`. With `render: "agent"` it peeks, and
`context` is the messages framed for an agent (`AgentMessageFraming`, at most 48 KB). `messages` is
then exactly the ones in `context`, which is what the plugin's hooks ack.

- `hook` (`session-start`, `user-prompt-submit`, `post-tool-use`, `stop`; sent by `bctl msg hook`) says where the agent's turn
  is, before the read: see [Answers reach the asker](#answers-reach-the-asker).

- With `willAck: true` (feature `msg.recv.willAck`), the returned messages are handed to this connection and stay in
  the mailbox until it sends `msg.ack`. No other reader is given them meanwhile. If the connection ends first they
  are unread again, so a lost reply loses nothing; a reader drops a message id it has already handled. `bctl msg
  recv`, `bctl tmux read-messages` and `message_read` read this way and ack once the messages were printed.
- Without `peek` or `willAck` (an older reader), the messages are removed once the reply was written. A reply that
  could not be written removes nothing. One lost after that (the reader died with it unread) is lost.
- During a hand-over to a new daemon a read that takes is refused with `reason: "upgrading"`.
- With `peek: true`, nothing is removed. Pair it with `msg.ack` for at-least-once delivery.
- `waitMs` (at most 600 000) long-polls until at least one message is present.
- `max` defaults to 50 and is at most 100.

### `msg.ack {as, ids? | all?, via?}`

Returns `{acked, remaining}`. It removes the named messages, or all of them. `via` (`ack` by default,
or `recv` / `hook` / `socket`) says how they were taken, for `msg.status`. For an answer of the user's it decides more: without
`via` the agent itself says it has the answer, so a reader that only hands mail over must send `recv` or `hook`. `all` leaves
answers the agent was not shown yet ("Answers reach the asker" below).

### `msg.waiting {processId, max?}`

Returns `{processId, address, unread, messages}`: the newest `max` (default 50, at most 100) messages
waiting in that terminal's mailbox, oldest first. It is how the user looks at them, and it **cannot
consume**: no parameter takes a message, no receipt is written and the idle ping is untouched. Any
window may ask, a paired phone included (it can already watch that terminal's screen), and a terminal
may ask about itself. Anyone else is refused `not-you`. The GUI relays it as `process:messages`, and
asks a daemon from before it the same through `msg.recv {peek: true}`.

### `msg.status {ids}`, `msg.relay {…}`, `msg.forwardResult {…}`, `msg.registerInbox {socket}`

See "Across hosts" and "Delivery to an agent without typing" below. `msg.send` also takes `label` (a
tool's own name, at most 64 printable characters, shown as a claim), and each result carries `status`:
`queued`, `delivered` or `failed`.

### `msg.signal {channel}`, `msg.waitFor {channel, waitMs?}`, `msg.lock {channel, waitMs?}`, `msg.unlock {channel}`

These carry tmux `wait-for` semantics (see below).

### Notification `process.message`

Sent to the window holding each recipient. It is forwarded to the frontend as `process:message`. The
payload is `{messageId, thread, replyTo, mode, from, to, toProcessId, text, sentAt}`. The sender's own
connection is never notified.

## Unread, as the user sees it

**The daemon owns "read".** A message is unread while it is in the mailbox. However the agent takes it
(`recv`, `ack`, a hook, its inbox socket), it leaves the mailbox, and the count goes down. A typed
message is on the terminal's screen and never counts.

The count travels as `mail: {unread}` on every `process.activity` push and `process.listActivity` row, so
every window and phone hears it, a page that reloads is right at once, and an arrival or a read asks the
activity tick to run now rather than at the next second. Clients display it and decide nothing.

**One mark in every view** (`CountMark`): an envelope and the count, on the dock icon, the dock card, a
collapsed dock column, the rail rows (a folded desktop's row sums its terminals; the narrow rail too), the
Inbox rows, the pane's title and the phone's terminal card and view. Pressing it lists who sent each
message, when, and its text. In the rail the row's menu (Shift+F10) has the same act for the keyboard. A
message the agent reads while the list is open stays in it, marked "Read by the agent".

**Versions.** `mail` is optional. An older window ignores it and still receives `process.message`. With an
older daemon the GUI fills a listing from `msg.directory`'s `unread`; after that, an arrival, or any
activity of a terminal that has unread mail, asks that daemon again. A count of arrivals is never shown. A
phone cannot read an older host's messages, and shows no count for it after its first push.

Not covered: an `/acp` chat's mailbox. A chat is no process and has no activity push.

## Delivery semantics

**mailbox**: queued per recipient address, FIFO in daemon arrival order. Messages from one sender are
also kept in order: `msg.send` is ordered per sender (see ordering keys). It is on disk before its sender
is told it was delivered ([Mail on disk](#mail-on-disk)). The states of a message, from sent to read, lost
replies, restarts and live upgrades included, are generated from the models that test them:

- [mailbox-durable](../states/mailbox-durable.md): a message's whole life, over the file;
- [mailbox](../states/mailbox.md): the unread count and the [idle ping](#idle-ping-mailboxping);
- [handover-requests-race](../states/handover-requests-race.md), [mailbox-reader-gone-race](../states/mailbox-reader-gone-race.md)
  and [mailbox-ids](../states/mailbox-ids.md): what the freeze, the look at the reader's connection and the ids protect.

**typed**: the daemon writes a single line into the target's PTY:

    [from %3 lead | m12-3f9a1c re m9-3f9a1c] the message text⏎

Rules for typed delivery:

- The text is made single-line. CR, LF and TAB become spaces, and every other control character
  (C0, DEL, C1) is removed, so a message cannot inject escape sequences or Ctrl-C into another
  program. Use mailbox delivery for multi-line content.
- Enter is pressed unless `submit: false`.
- It is refused unless the target is `idle` or `needs-input`, so a message never lands in the middle of
  a running command. `interrupt: true` overrides this.
- It is meant for agent TUIs (Claude Code's input box). In a plain shell the line runs as a command,
  and an unrecognised shell reads as `unknown`, so it is refused without `interrupt`.
- It respects `OwnershipGuard`: a terminal held by another non-window client refuses with
  `reason: "held"` and `holderClientId`. A terminal held by the user's window refuses with
  `reason: "user-held"` and no holder ID.
  `force` takes a holder id or an array of them, and there is no automatic retry with it: the
  terminal stays refused until the caller names the holder (`--force <clientId>`, MCP `force`). When
  the user's window holds it, `force` is `user`, and the user is asked. A sender in the same tmux
  session as the target, or connected to it by a proven report-to link, can type without `force`.
- It waits for the user's unfinished line (below), `interrupt` or not.
- It never goes into a dialog (below), `interrupt` or not.
- "Delivered" means the bytes reached the PTY, not that anything read them.

### A dialog in the way

An agent's permission prompt, question or dialog takes an Enter as an answer, and one choice is always preselected: at
"This session belongs to another account" it is "Exit Claude Code". So no line the daemon types by itself goes in while the
terminal shows anything but the agent's input box:

- **Which lines**: typed messages (also `whenReady`, `interrupt` and from a phone), the idle ping, the daemon's and the
  backlog's own notes, auto-continue, and "Run again". Not the user's own keys, a pressed answer, or `term send`.
- **The rule** is `ManagedProcess.InTheWayOfALine`, asked in the one gate every line passes (`TerminalInputWriter`) right before
  the line and before each Enter. For an agent known to draw an input box (`AgentCatalog`, Claude Code) the box itself must be on
  the screen (`ActivityClassifier.ShowsInputBox`); any other agent is refused while it is at a question. A plain shell is
  judged as before.
- **The message** goes to the target's mailbox, where it is saved and can be read, and is typed once the box is back. Then it is
  not unread any more. Read first, it is not typed (`message.typed` with outcome `read`). When the wait runs out (`timeoutMs`; 30
  minutes for a plain typed send) it stays in the mailbox and is announced like any other.
- **The answer** is `queued: true`, with `inTheWay` (the question's words, or `""` when there is only no box to see) and a `note`.
- **A dialog that comes up between the line and its Enter** gets no Enter: `submitted: false`, no `enterPresses`. The text is
  typed and must not be sent again; the daemon presses its Enter once the question is answered, if the line is still in the box.

Model: [typed-line-turn](../states/typed-line-turn.md).

### Draft wait

If the user is halfway through typing in the target terminal, a typed line would be spliced into
theirs. So the daemon tracks, per terminal with a screen, whether the USER has an open draft
(`UserDraft`, on `ManagedProcess`), and typed delivery waits while one is open: until the user submits
or clears it, or until the draft window has passed since their last key. Then it goes in anyway (a
walked-away draft must not hold messages forever; herdr-core's rule) and the result says
`draftExpired: true`. The wait is not a refusal and has no fixed deadline of its own: the request's
`$/progress` heartbeat keeps the caller's silence deadline alive, and a cancelled request stops waiting.
After a wait the activity check runs again, so a line is refused `busy` if the user's Enter started a
command.

- Only input from the user's window feeds the draft: a connection that declared itself a window
  (`desktop.subscribe` / `surface.list {window: true}`) and never presented a process token. An agent's
  input never opens a draft, but its Enter, Ctrl-C or Ctrl-U ends one: that line has gone.
- Printable text and each UTF-8 character count one; Backspace/DEL take one back. CR, LF, Ctrl-C and
  Ctrl-U end the draft, as do their kitty (`CSI 13 u`, `CSI 99;5 u`) and win32-input-mode forms.
  Shift+Enter (`CSI 13;2 u`, ESC CR in one write) does not.
- Bracketed paste counts its text; an Enter inside a paste does not submit.
- Escape sequences type nothing: cursor and function keys, Alt+key, mouse reports, focus in/out, and the
  terminal's own REPLIES that the window forwards as input — `CSI … R` (cursor position), `CSI ? … c`
  (device attributes), `OSC 10/11 ; … BEL|ST` (colours), DCS and APC strings. A legacy Alt+] sends the
  same bytes as an OSC opener, so what follows an opener counts provisionally and is taken back when a
  terminator proves it was a reply. Sequences split across writes are reassembled.
- A lone Esc does not clear: a shell reads it as Meta, an editor as "leave insert mode". On an ambiguous
  key the tracker holds (a delay) rather than clears (a splice).
- A program stopped with Ctrl+Z gets no Ctrl+C, Ctrl+\ or Ctrl+Z until it is resumed. A `process.input` that is
  nothing else is refused with `program-stopped`; one with other keys too is written without them and its reply
  says `signalKeysDropped: true`. The user's own window gets `written: false` with that reason, not an error.
- The same wait applies to `process.input` from anyone but the window when the input presses Enter
  (`bctl term send --enter`, `tmux send-keys … Enter`, `link`'s report to a parent): its reply then
  carries `waitedForDraftMs` / `draftExpired`. Input without an Enter is not held — it submits nothing.
- The window is `BEAGLE_DRAFT_WAIT_SECONDS` in the daemon's environment: default 60, `0` turns the wait
  off, at most 600. It is read once at daemon start (`ProcessRpcHandler.DraftWait`).
- Mailbox delivery and exit reports (`DeliverExitReport`) never type, so they never wait. The idle
  ping (below) does type, and waits like a typed send — but never goes in over an unsent line.

### Typed when ready (`whenReady`, `bctl msg send --typed --when-ready`)

A plain typed send is refused `busy` while the target works, which leaves the sender to poll and retry.
With `whenReady` the daemon holds the line instead and types it when the target is next ready. It is the
"wait until ready" mode of the input writer (`InputPolicy.TypedMessageWhenReady`), not a second path:

- **Ready** is the typed gate (`idle` or `needs-input`) and no unsent text of the user's in the terminal.
  Unlike a plain typed send, it never goes in after a walked-away draft: an unsent line keeps it waiting.
- **The wait is the daemon's.** It wakes on the target's activity changes (every classifier verdict feeds
  `ManagedProcess.NextActivityChange`; the activity tick asks for one each second) and on its draft's, and
  looks again each second besides. Nothing polls the screen from the client. The request is answered at
  once — with the outcome when it is decided straight away (ready now, or refused), else with
  `reason: "queued"` — and the wait does not end when the sender disconnects.
- **Every guard runs again when it is typed**: the holder rule (the sender's token re-proven, so a sender
  that has exited is related to nothing), the user's Allow for a window-held terminal (asked then, not
  when queued), the draft. A holder that refuses without `force` refuses at once, as it would later.
- **Its Enter is confirmed.** The line goes in, then Enter on its own once the input box shows the line,
  at most 300 ms later (an agent CLI takes a line and Enter in one burst as a paste, and the Enter
  becomes a newline in its box). 1.1 s after that Enter, the daemon reads the agent's input box again
  (`ActivityClassifier.InputBoxText`: the rows between the last two horizontal rules). Still holding the
  line (or a `[Pasted text` placeholder): Enter again, up to 3 more times, waiting 1.5, 2 and 3 s,
  then `not-submitted`. Empty, or the agent's busy marker up: `submitted: true`. No box on screen
  (a shell, an agent that draws none): typed, `submitted` absent — and no further Enter, since an Enter into
  something the daemon cannot read may answer a question.
- **Bounded, and never silent.** `timeoutMs` (default 30 min, at most 24 h), 16 held per target, 256 per
  daemon (`queue-full`). Messages to one target are typed in the order sent, one at a time. Every held
  message ends in exactly one `message.typed` event (`docs/features/events.md`) with its outcome:
  `typed`, `not-submitted`, `timed-out`, `exited`, `draft-present`, `held`, `user-held`, `user-declined`,
  `user-no-answer`, `user-no-window`, `user-not-asked`, `no-terminal`, `no-input-box`, `read`. When the sender was answered `queued` and the outcome is anything but
  `typed` or `read`, the sender's terminal also gets a note in its mailbox from `beagleterm`, which the idle ping
  announces. A held message lives in the daemon's memory, unlike a mailbox message, and does not survive its restart.

Mailbox delivery reaches anything that runs `bctl`. Typed delivery reaches anything that reads its
own terminal. An agent idle at its prompt reads nothing until something types into it, so the daemon
does that for mailbox mail: the idle ping.

### Idle ping (`MailboxPing`)

When a terminal has unread mailbox messages and its agent's turn is over, or ends, the daemon types one
line and presses Enter:

    [beagleterm] 1 unread message from %9 claude (m1-3f9a1c): read it with message_read (or bctl msg recv)

Several messages name the count, up to three senders and five ids. The line carries addresses and ids,
never a body.

- **Who gets it.** A terminal with a screen, a process token (`BEAGLE_PROCESS_TOKEN`: it can read its
  mailbox), an agent CLI the daemon recognises in it (`ManagedProcess.DetectedAgent`, the classifier's
  own rule — spawned as one, or found running under the shell), and a verdict that is not the
  generic stdin match. A plain shell never gets one: the line would run as a command. Nor does an
  agent the classifier knows only by name (aider, …) or by some of its questions (opencode, whose
  permission and question dialogs it reads, and no other dialog): `ActivityClassifier.HasPromptRules` is
  false, its idle only means quiet, a question on its screen reads the same, and the Enter could
  answer it. The daemon logs `ping skipped: no prompt rules for <agent>`.
- **When.** Two triggers, no poll of its own: a pingable message is delivered while the agent's
  turn is over, or the activity tick (`ActivityPublisher`) sees the turn end with a ping owed. "Over" is
  `idle`, or `working` only because of a background job the agent left running
  (`TerminalInputWriter.AtPrompt`): it sits at its prompt, and the job may run for hours. Never in the
  middle of a turn, never at `needs-input` (the Enter would answer the prompt's highlighted choice).
- **Many agents.** Two pings of one daemon are at least 2 seconds apart (`MailboxPing.Spacing`), so a
  message to many agents does not start all their turns at once. Each is checked again when its turn comes.
- **What the sender hears.** For an agent that is not in a turn, the `msg.send` result has `state` (`idle`,
  also with a background job running, or `needs-input`) and a `note`: that it is woken now, or why not
  (an unsent line of the user's, an open question, `noPing`, pings off). `bctl msg send` prints it. A
  message to another host does not carry it yet.
- **The user's line.** It waits for the user's draft like a typed send (`BEAGLE_DRAFT_WAIT_SECONDS`),
  then re-checks everything. Unlike a typed send it never goes in after an expired draft: any unsent
  text left in the terminal skips the ping, and the end of the next turn tries again.
- **Held terminals.** No ownership check and no Allow / Deny question: the ping is the daemon's own
  fixed line, on the user's behalf, typed only into an idle agent with an empty input line. A question
  per mail would interrupt more than the line it guards.
- **Once per batch.** The gate is on the mailbox (`ProcessMailboxes.TakePing`). A pingable arrival arms
  it; a ping disarms it; a read (`msg.recv` without `peek`) or an ack re-arms it for whatever is left
  unread. So an agent that ignores a ping is not pinged again until new mail comes, and a message read
  before the terminal goes idle is never pinged.
- **Switches.** `noPing: true` on `msg.send` (`bctl msg send --no-ping`, MCP `message_send`
  `no_ping`) for one message; `BEAGLE_MAILBOX_PING=off` in the daemon's environment for all of them.
- Every ping is logged to the daemon's `server.log` (`msg.ping:` address, trigger, ids, senders).

## Mail from linked children (`op start --report-to`)

A process spawned with `BEAGLE_REPORT_TO` in its environment (`bctl op start --report-to
<id|%N|self>`, MCP `run_command {report_to}`) is linked to that parent. The daemon mails the parent
on the child's behalf: the message comes from the child's address, in mailbox mode.

| When | Text | Link needed |
|------|------|-------------|
| the child exits | `[op <id> exited <code>] <command>` + the screen's last lines | any (`ExitReport`) |
| the child enters needs-input | `[op <id> needs input] <name>: <evidence, else its status text, else the screen's last line>` | proven |

A link is **proven** when the spawner's token is the parent's, or the window spawned it
(`ProcessRpcHandler.DecideLink`). The needs-input note requires a proven link. An exit is reported
once, but a wait can recur for as long as the child runs. With an unproven `reportTo` (text any
client can write), one client could point a stream of daemon-signed notes at a mailbox whose owner
never asked for them.

A note is sent once per wait: on the transition into `needs-input` as the activity tick computes it
(`ActivityPublisher` → `ProcessRpcHandler.ObserveLinkedActivity`, covering OSC 7501 `state=blocked`,
`activity report` and the screen classifier). Notes from one child are at least
`MinAttentionNoteSpacing` (15s) apart. A wait that starts inside that window is held, not dropped:
it is noted once the spacing has passed, if the child is still waiting.

### Started by an agent (`BEAGLE_STARTED_BY`)

An operation does not get its caller's environment. When an agent runs `bctl op start` (a variable of its
tool, such as `CLAUDECODE`, says so) or calls MCP `run_command`, the child gets `BEAGLE_STARTED_BY=agent`,
so that a tool in it can tell an agent's work from the user's. Without it the child counts as the user's.

### End with parent (`process.spawn {endWithParent: true}`)

By default a child outlives its parent: `op start` exists to run work that outlives you. When it
should not, opt in with `bctl op start --end-with-parent` (MCP `run_command {end_with_parent}`).
The daemon then ends the child when its parent leaves the process index, whether it exited, was
killed or was swept (`RaiseProcessGone` is the one place every way out passes). It uses the
termination `process.kill` uses. A chain ends link by link: each ended child leaves the index the
same way and ends its own end-with-parent children.

- The parent is `BEAGLE_REPORT_TO` when named, else the spawner's own terminal (its token).
- Only a proven link counts. An unproven `reportTo` never causes a kill: that would let one client
  end another's work by naming a parent that then dies.
- The spawn is **refused**, and nothing runs, when the option cannot be honoured: `no-parent` (no
  report-to and no token), `unproven-parent`, or `parent-gone` (the parent already left the index).
  It is refused rather than started and then ended, because the parent's departure has already
  happened, and a command that runs for a moment before it is killed can already have done half its
  work. If the parent leaves between the check and the child's registration, the child is ended at
  once.
- Why it ended is recorded in three places: the daemon log (`process.endWithParent`), the operation
  record (`op get` → `endedWithParent: "%3"`), and the `process.exited` event (`endedWithParent`).
- The child's persisted transcript is kept. Deleting it is the user's act (`process.kill`). Nothing
  here touches layout rows. A daemon restart already ends every process, so nothing is persisted.

`term split` / `terminal_split` show an existing terminal; they spawn nothing and take no flag. tmux
`split-window` panes are related to their leader by session, not by a report-to link.

## Mail on disk

The `inbox` table sits beside the posts in `posts.db`, in the daemon's data directory, readable by its user alone.
It is additive: an older daemon ignores it. Commits are synced before the sender is answered.

- **What a row holds**: the message, its state and its receipt. The recipient and a sender on this host are named by
  process id, because pane numbers start again in the next daemon. No connection id and no process token is stored,
  and the text goes through the output redactor, so a leased secret in a message is delivered from memory but saved
  masked. Reading or dropping a message deletes its text. The newest 4 096 settled rows stay, without text, for
  `msg.status`, `replyTo` and the duplicate check.
- **Live upgrade**: the old daemon stops taking and handing out mail before it gives up its socket. The new one gives
  each adopted terminal its mailbox back. A message sent or acknowledged meanwhile waits and is passed on to the new
  daemon ([requests during the hand-over](../design/live-upgrade.md#56-requests-during-the-hand-over)). If the hand-over
  fails, the old daemon carries on with the same mail and serves what waited.
- **Restart**: mail whose process the new daemon does not have is held, not pruned: its fate is unknown.
- **Exit**: a process that the running daemon saw end loses its unread mail (`dropped` in `msg.status`), and each sender
  that is a terminal or chat gets a message that says so. The mail is held until the sender has been told, so a full
  mailbox or a restart in between only delays it. A sender on another host is told through the outbox
  ([Across hosts](#across-hosts)): when its host is away, once it is back. Until then `msg.status` still says `queued`. A
  host whose BeagleTerm is too old to say which host it is gets no such message, only `dropped`. If the process ran an
  agent whose conversation is known, the mail waits for the process that resumes it instead, and nobody is told anything.

## Answers reach the asker

An agent that asks the user something (`notice_post` with `question`, a page's actions, an interview, a `q_…` round) is often
gone on to other work by the time the user answers, and never calls `notice_wait`. The user's act was queued for a wait and
saved (`unheard_answers`), and nothing else told the agent: the agent kept telling the user it was waiting for them.

Now every act — an answer, a pressed action, a dismissal — that no wait is open on is also a message in the asker's mailbox
(`AnswerMail`), signed `user (answer)`, with the id `a-<eventId>`. It arrives as mail does: the plugin's hooks put it in the
agent's context, `message_read` reads it, and the idle ping wakes an idle agent. Its text names the question and the post's
id, the labels chosen and the user's own words; a value of a masked field is never in it, only the field's name, with the
wait that returns it (`bctl surface wait <id>`; the post keeps no masked value, so `notice_wait` has none). An act given
more than two minutes before it is read says when ("answered 3 h ago (…)"), and when the
card was since asked again under the same key or taken back, it says that too, so the agent does not act on a stale
question. A panel that asked nothing, or a card put away after its answer, is named and said to be closed: never a question
dismissed without an answer.

**One record, not two copies.** The message is the act's. Reading it is hearing the act (its row goes); a wait that takes the
act takes the message back, unread or not, without it counting as read twice. While a wait is open on the act's surface the
act is not mailed at all, so the normal case adds nothing anyone sees; an act whose wait's reply was then lost (`Release`) is
mailed then. A reply to a notice that asked for free text only was already mail (`via: "mailbox"`) and is not mailed again.

**Heard when the turn ends.** An agent whose hooks report its turns (the beagleterm plugin in Claude Code: `bctl msg hook`
sends `hook` on every read) has not heard an answer when it was shown it: a turn that crashes or is
compacted away has not acted on it. Such a read makes the message `Shown` — no longer unread, not yet read; `msg.status` says
`delivered`. The `Stop` hook ends the turn and makes what was shown heard. A `SessionStart` (a crash, a resume, a compaction) shows anything
still `Shown` again, because the conversation may have lost it. A prompt does not: Claude Code sends that hook for every prompt queued in a
running turn, and an interrupted turn keeps what it was shown. Until it is heard, a wait still returns it. An agent that acks the answer itself (`bctl msg ack <id>`, `message_ack`) says it has it: heard at once. `--all` settles only
what was already shown; an answer the agent has not seen stays unread.
An answer with a masked field is heard with its mail like any other. Its value stays in the daemon's memory for
`bctl surface wait <id>`, because the mail only names the field: until a wait on that surface returns it, the surface asks
something new (posted again, or updated with other data or actions), the terminal ends, or an hour after the mail was read. It is never on disk. `Shown` is held in memory: a new daemon shows it again. Agents without such hooks
(Codex, OpenCode, Gemini CLI, Copilot CLI, and Claude Code without the plugin) keep the plain rule: what they read is heard.

**When the asker is gone for good** and its answer could not go on to the backlog ([below](#an-answer-nobody-is-left-to-hear)), the answer stays on its card and the card says the asker never received it (`answer.
neverHeard`; the window reads "never received: its terminal ended first"). An agent that can be resumed gets the message
when it is resumed, as any mail ([below](#an-agent-that-is-closed-and-resumed)).

**Acts saved before this.** At start the daemon mails every act still in `unheard_answers` to its asker, with the time it
was given. Mailing one twice is one message (its id is the act's).

Modelled in `tests/Statewalk/models/answer-is-heard.kdl`.

## An answer nobody is left to hear

A question belongs to the work it was asked for, not to the terminal. Each post records the backlog item its terminal ran, or
whose conversation it had resumed, and that item's task in its tracker (`Post.Work`). When the user answers and no live process holds the asker's conversation, the answer goes on
to the backlog (`AnswerHandoff`, called from the passes of `ConversationFollow`):

- **To the asker's item.** A finished or failed one is in line again; one that waits keeps its place. Its task and its plan are not
  rewritten: the item carries the answer (`answers` in `backlog.list`), and its next agent is started with the question and the
  answer, word for word, after the task, and with the rule that an answer approves only what was asked. The planner reads it too.
  When another agent is already at work on the item, that one is told in its mailbox. The answer counts as taken once it has read
  that; if it ends first, the item is in line again with the answer.
- **Or to a new item** in the question's project, titled `Answered: …`, when the asker ran no item, or that item was removed or its task is
  closed in its tracker. Further answers to the same asker join it.
- **When.** An answer given after the asker ended goes on at once. One the asker was given while it ran, and had not heard, waits ten
  minutes for somebody to resume the conversation: a computer that starts again brings its terminals back one by one. Whoever
  resumes the conversation first gets it instead, as below.
- **Once.** The item has the answer first, under the id of the user's act; then one transaction in `posts.db` marks the post (`handed`)
  and removes the copy kept for the asker, and its mail is taken back. A daemon that ends in between finds the act on the item and only
  finishes the rest, before anything is given to an agent that resumes the conversation.
- **What the window shows.** The card says beforehand that an answer goes on (`handsOn`) and afterwards to which item. A project's page
  lists the answers nobody has taken yet (`untaken`): not read by the agent, not on an item.

An item that carries an answer is not dropped when its source gives the task to somebody else (it fails, and says why), and it cannot be
moved to another host. An item whose last agent may still be at work
is left to the user, and takes the answer once they retry it. A dismissal is not handed on. Nor is an answer with a sketch or a
recording, which came in pieces only the asking program can put together, or one that a daemon kept that did not hand on yet: both
stay on the project's page and wait for a resume. Nor is an answer to a question whose terminal was in no project's folder: that one
waits for a resume, as below. A question from a plain program ends with that program, and an answer with a masked value is refused once
its asker is gone, because such a value is never saved.

Modelled in `tests/Statewalk/models/answer-handoff.kdl`.

## An agent that is closed and resumed

A resumed agent is a new process with a new id. What waited for the old one is given to it: unread mail, answers it has
not heard, and questions still open (`ConversationFollow`, table `agent_conversations` in `posts.db`).

- **Proof.** The daemon links two processes only by its own record of the conversation each one runs: the session id in the
  command it started the agent with (`--resume`, `--session-id`), the id the agent reported over its terminal's secret
  (OSC 7577, the init line of a `/claude` chat), or an ACP agent's own session id. A process that says it continues another one
  (`continueOf`) proves nothing and gets nothing, unless the user says so (below).
- **Once, in order.** Rows are given the new process id; they are never copied. Mail moves in one transaction, questions and
  answers in another. A message that a reader is being handed stays until that reader acknowledges it or is gone.
- **One holder.** Of the live processes that run one conversation, the first that took it up holds it. A second one gets
  nothing. After 5 seconds the Inbox says that one conversation runs in two terminals. The second takes over when the first
  ends or leaves the conversation.
- **A fork is a new conversation** (`--fork-session`). It gets nothing.
- **Leaving a conversation.** After `/clear`, the terminal runs another conversation, and what waits belongs to that one. When
  an agent quits to a shell that still runs, its mail stays in the shell's mailbox until the conversation is resumed elsewhere.
- **Nobody has resumed it.** What the user answered goes on to the backlog ([above](#an-answer-nobody-is-left-to-hear)). Everything else stays on disk for 90 days. The Inbox says what waits and shows the command that
  resumes the conversation. An open question can still be answered (`awaitsResume` on the post), and a reply to a notice is
  kept. A message from another process to the ended one is refused (`exited`), as before.
- **An agent whose conversation is not known** (it reported no id) leaves its open questions open too, for the same 90 days.
  The user can answer them, and the answer goes on to the backlog as above. While a question of its is open, what the user sent it is kept
  too. Mail from others is not: they are told that it was not read. Nor are BeagleTerm's own notes to it. Another agent gets
  what is kept in two ways only: the user gives it (below), or an agent was started in the same shell afterwards and its
  conversation is known. Then what the terminal still had open counts as that conversation's, and whoever resumes it gets the
  earlier agent's questions and answers too. The process is the terminal: while its shell still runs, the next agent started
  there reads what the one before it asked and was answered, as it reads its mail.
- **Another agent goes on with the work.** An agent in a new conversation says so with `bctl notice takeover <question-id>`
  (MCP `notice_takeover`, `notice.takeOver` on the wire). Saying it gives it nothing. The user gets one card that names both
  agents, where each runs or ran, and the questions. Only a press on it gives what waits to the other agent, all of it, as if it had
  resumed the conversation; the agent that asked can never press it. It is told in its mailbox how it ended.
  - Only what an **ended** agent left can be asked for (`still-runs`, `resumed`, `nothing-waits` otherwise). The user is asked once per
    pair of agents (`asked-before`), and an agent has one card open at a time (`one-at-a-time`). A card put aside with "Mark read"
    is not decided: it can still be pressed, and the agent is told to go on without it (`put-aside` when it asks again).
  - What still arrives for the ended agent until the press goes with the rest. No bound on the number of notices takes a card that waits.
  - The card goes by itself when the first agent is resumed, when nothing waits for it any more, or when the other one ends. When
    that happens after "Give them" and before the hand-over, the card says that they were not given. Once the hand-over has begun the
    card has no buttons, and it is only finished: also after a restart, and also when mail was just being read. If either agent goes
    before all of it has moved, the card and the other agent say that not everything was given.
  - The card is the record: a daemon that takes over in between finishes what was decided. That a pair was asked about and
    the card cleared is only known until the session server restarts.
- **Who asked decides, not how.** A question with a summary is a notice, and one with only a title and options is a round of the
  open question protocol. Either way it is the agent's when the agent asked it, also through a shell it ran `bctl` in, and it
  waits for the conversation (`Post.OfAgent`).
- **Dismiss gets rid of one you no longer care about,** on the card in the window and on the phone. The agent that resumes
  the conversation is told that it was dismissed, and `bctl notice wait` says so at once. The Inbox does not ask you to
  resume an agent for a dismissal. One whose question another terminal asked again under its key is told `replaced`, for up to
  90 days after it ended.
- **A question never goes without a word.** No bound on the number of notices takes one that still waits; when a host is full
  of them, the next post is refused (`full`). It ends answered, dismissed, withdrawn, replaced under its key, or `poster-gone`
  (its terminal ended and it was no agent's, or nobody took it up in 90 days). `bctl notice wait` then exits 3 and says which, also in a terminal that did
  not ask, and `bctl notice list --closed` lists the ones that ended.
- **Not before the daemon knows who runs.** Nothing is given away while terminals may still arrive from another daemon: during a
  live upgrade, a crash recovery, or while a terminal's host does not answer.
- **The resumed agent is told** by a message from BeagleTerm, which lists the answers and the questions that are still open.

Limits:

- An agent whose conversation the daemon cannot prove is not followed. That covers agents that report no id, and a Claude
  typed into a shell whose hooks do not report. On Windows no terminal can report (OSC 7577 is offered on Linux only), so
  only a Claude started with `--resume` or `--session-id` is followed there.
- **A session server that runs elevated, or as root, follows no agent.** It keeps no resume records unless
  `BEAGLE_RESUME_ALLOW_ELEVATED=1` ([AI CLI hooks](../guides/ai-cli-hooks.md)), so it knows no conversation.
- When an agent that is not followed ends, no other agent is given its open questions unless the user says so: an answer
  goes on to the backlog. Unread mail from others is dropped, and its senders are told ([Exit](#mail-on-disk)); so is mail
  from the user when no question of its is open. An answer it had not heard goes on to the backlog when a question of its
  was still open as it ended; otherwise it stays on disk under its old id, where nobody reads it, and the project's page lists it.
- What a program that is no agent asked is closed when its terminal ends ("Its terminal ended, so nobody is left to hear an
  answer").
- An `action` notice with buttons is no question here: over the bounds, an old one that nobody pressed can make room for a
  newer one. Whoever waits on it is told (`over-cap`).
- A question that a script of the agent's asks over the open question protocol, with the script's own pid or its connection,
  ends with that script. The daemon reads from the process table whether the agent or a program it ran is asking. Where there
  is no process table (macOS), a title-only question by `bctl` counts as a program's own.
- A masked value is never saved, so a form with one cannot be answered while its agent is gone.
- A program in a terminal holds that terminal's secret and could report a conversation that is not its own. It runs as the
  same user, who can read the conversation's file anyway.

## Bounds (checked before anything is stored)

| Bound | Value |
|---|---|
| mailbox message text | 16 384 chars |
| typed text | 4 096 chars after sanitising |
| `whenReady` messages held | 16 per target, 256 per daemon (`queue-full`); each at most 24 h |
| messages per mailbox | 256 (`mailbox-full`) |
| mailboxes | 1 024 |
| unread on a host in all: in mailboxes, held for ended processes, and held until a sender is told | 5 000 messages, 4 Mi chars (`store-full`, said to the sender at once); a note that says what was not read always fits, as that makes room |
| mail held for processes this daemon has not got, or whose sender is still to be told | 90 days; then it is dropped, logged. A file with more than twice the limit above loses the oldest, mail an agent will resume last |
| recipients named in one array | 64 |
| `recv` max | 100 per call |
| `recv` / `waitFor` / `lock` wait | 600 s |
| recent-message index (for `replyTo`, `retryOf`) | 4 096 ids, oldest dropped |
| address, thread, channel name | 128 / 128 / 64 chars |
| channels | 256 |

The JSON frame itself is already bounded by `ServerClient.MaxFrameChars`.

## Ordering keys (`DispatchOrdering`)

- `msg.send`: one chain per sender (`msg-from:<from>`). A sender's messages arrive in the order it sent
  them, and different senders never wait on each other. A typed delivery writes to the target directly,
  not through the target's `process:` chain. The target's own input chain belongs to the client that
  holds it, which is a different client.
- Everything else is unordered: `msg.directory`, `msg.recv`, `msg.ack`, `msg.signal`, `msg.waitFor`,
  `msg.lock`, `msg.unlock`, and every `delivery.*`: the receiver checks the order of a conversation itself, and takes
  hand-overs one at a time. A long-poll must never block another request, and the store is thread-safe.

## Trust model

The daemon's socket is per-user (owner-only permissions). Each terminal is started with a secret
token; `bctl` and the MCP server send it, and the daemon maps it to that terminal.

- For callers other than the user's local window, `from` and `as` must match the terminal identified by
  the caller's token. Naming another terminal returns `not-you`; naming a terminal without a token
  returns `no-identity`. The user's local window may act for any terminal. The daemon also records the true
  connection as `fromClientId`.
- `bctl` passes `--from` and `--as` through, and the daemon decides.
- Reading a mailbox needs that terminal's token too; the user's window may read any mailbox.
- Limits: the token is in the process environment, so another process of the same user can read it.
  Mailboxes are for coordination between your own agents, not a confidentiality boundary against
  programs of the same user.

## tmux extension (fake tmux)

Real tmux semantics are kept where tmux has the command. Extensions:

- `list-panes -a` / `-s` lists every pane the daemon has (every window). These BeagleTerm format
  variables work on any `list-panes`: `#{beagle_process_id}`, `#{beagle_state}`, `#{beagle_kind}`,
  `#{beagle_accepts_typed}`, `#{beagle_unread}`, `#{beagle_desktop}`, `#{beagle_address}`. They are
  prefixed so they never shadow a real tmux variable.
- `send-message [-t target] [-T] [-I] [-n] [-r msgid] text…` sends to a pane, window or name.
  `-T` is typed delivery, `-I` interrupt, `-n` no Enter, `-r` reply. Not a real tmux command.
- `read-messages [-p] [-w seconds] [-n max] [-F format]` reads this pane's mailbox (`-p` peeks). Not a
  real tmux command. It is deliberately not named `show-messages`, which in real tmux prints the
  server's message log.
- `wait-for [-L|-S|-U] channel` now has real semantics: `-S` wakes every waiter, or marks the channel
  woken for the next waiter when there is none; a plain wait blocks; `-L`/`-U` lock and unlock. It used
  to be a no-op. A lock held by a client that dies stays held until the daemon restarts, as in tmux.

## MCP tools

The tools are `process_list` (`all_hosts`), `message_send` (`mode`, `to`, `text`, `reply_to`, `interrupt`, `submit`),
`message_deliver` (`to`, `text`, `label`), `message_status` (`ids`), `message_read` (`wait_seconds`, `peek`, `max`)
and `message_ack`. Broadcast is `message_send` with
`to: "@N"` or `"*"`, not a separate tool. The descriptions tell the agent when to choose `typed`
(the target reads only its TUI) and when to choose `mailbox` (the default: it does not interrupt and
survives until read). The MCP server identifies its terminal by the terminal token in its
environment, like the CLI.

## Across hosts

`host/target` reaches a process on another host a BeagleTerm window is connected to, now or later. Daemons never talk to
each other and do not trust each other: a window is the only component that reaches several hosts, so it is the
**courier**. The owners are `MessageRpcHandler.Delivery` and `DeliveryStore` in the daemon, and `DeliveryCourier` with
`MessageHosts` in the GUI backend. The states are in [outbox-courier](../states/outbox-courier.md),
[outbox-two-couriers](../states/outbox-two-couriers.md), [outbox-drain](../states/outbox-drain.md),
[outbox-now](../states/outbox-now.md), [outbox-phone](../states/outbox-phone.md),
[outbox-same-id](../states/outbox-same-id.md) and
[outbox-old-receiver](../states/outbox-old-receiver.md).

1. The sender's daemon proves the sender by its token, as for a local send, and writes the message to its `outbox` (a
   table in `posts.db`). Only then is the sender answered.
2. A window says which hosts it is connected to (`delivery.courier`), reads what waits for one of them (`delivery.pending`), hands
   it to that host's daemon (`delivery.accept`) and brings the answer back (`delivery.settle`). It keeps nothing, so it may stop
   at any step. It uses only bridges that are connected: a message never starts a host's session server.
3. The receiving daemon saves the message, its id and the answer in one commit. Handed the same id again, it gives the same
   answer. Two windows at once are therefore harmless.
4. The recipient sees `host/address`, where `host` is the label of the bridge the window read the message on. A reply goes
   to the host and the process it came from, whatever they are called by then.

**What the sender is told.** When the host is connected, `msg.send` waits up to 10 seconds and answers with the result:
delivered, or refused as a local send is refused. Otherwise the result has `delivered: false`, `queued: true`, a `reason`
and a `note` that says it has not arrived: `host-away`, `no-answer`, `old-window` (the only window attached is too old to
carry), `same-id` (two machines share one BeagleTerm id, because a disk was copied), or `host-replaced` (another installation answers
at that address now). `now: true` refuses instead of keeping the message. A message that ends any other way than delivered
after the send returned puts a message from BeagleTerm in the sender's mailbox, once.

**Which host.** The daemon resolves the name among the hosts windows have told it of (`peers`): a name only one host has
first (bridge key, connection key), then any name. Among several it takes the one that is connected, else the send is
`ambiguous-host`. A host it never heard of is `no-host`, or `no-window` when no window is there to say. A host is known by a random id
in the file `host-id` in its data directory, so a new name, or a lost `posts.db`, does not lose its mail.

**Order, and why it never blocks for good.** Messages of one terminal to one recipient arrive in the order they were sent. Each is handed
over with the id of the one before it that is *still on offer*, and the receiver refuses it (`out-of-order`) when it never had
that one. The sender works this out every time the list is read, so a message that was refused, given up or settled is never
named, and a receiver that lost its file is asked for nothing it cannot know.

**One conversation never holds up another.** A courier reads the list to its end. What it cannot hand over is set aside with
what comes after it in the same conversation, and the rest goes on. After a hand-over that failed or was not answered, the courier
asks the receiver whether it can take and save anything now (`delivery.accept {check: true}`, through the same lock and the
same file). If not, the fault is the host's: the pass ends and no message is blamed. If so, it is the message's own, and the courier
reports it (`failed`). After 10 such failures over at least an hour the sender's daemon ends the message as `uncertain`
and tells its sender, and what comes after it goes on. `uncertain`, because a daemon that failed may still have saved it.

**Secrets.** A message for another host is kept on disk here, so a stored secret or a terminal's token is taken out of its text
first. Nobody is left to find that out: the sender's answer has `redacted: true` and a `note` that names `bctl secret run`, and the text
the recipient gets begins with `[BeagleTerm removed what looked like a secret from this message. Its sender was told.]`.

**A note about now.** BeagleTerm's own notes to a terminal on another host (a run over its booking) are wanted now or not at all.
Such an item is offered by the daemon whose caller waits, and by no later one. A courier must claim it first, and is granted the claim only
while the caller waits. When the 30 seconds are over, an unclaimed note is deleted: nobody has it, and nobody will. A claimed one is in a
courier's hand, so its report is waited for 40 seconds more, longer than the courier itself waits for the receiver.
After that nobody can say whether it arrived, and it is not handed over again.

**90 days.** The sending daemon stops offering a message 90 days after it was sent, by its own clock. The message stays in the
file, unlike other settled ones, until 2 000 newer ones have settled. Most senders have ended by then, so the Inbox says it too, in one
notice with the latest of them. A clock that jumps ahead ends messages early, and their senders are told. One that is set back offers
them longer. Neither makes a message arrive twice, because the receiver counts no days: with each hand-over the sender
says which is its oldest open message, and the receiver forgets an id only when it is older than that and not among the
newest 2 000 of that host.

**A receiver that is older than this** cannot tell a repeat. A window claims the message first (`delivery.claim`, granted once)
and then sends it through `msg.relay`. If the window or the daemon goes before the answer is recorded, the message is
`uncertain`: the sender is told that it may or may not have arrived and was not sent again.

**The phone service.** Between two hosts that no BeagleTerm window connects, the phone service (`bctl web`) is the courier: it stays attached to the
user's hosts (`RemoteHostWatch`) and runs the same `DeliveryCourier` (`PhoneCourier`). The daemon decides at every call, for the other host of that call.
Only a window that says it reaches that host (`delivery.courier`) holds the phone service back. One that is not connected to it, or is too old to carry,
holds nothing back, however long it stays open. Held back, the phone service is refused the list, a claim and a hand-over (`window-open`). An answer it
brings back is always taken. It is told when a window that reached a host no longer does, also when that window stays open (`delivery.windowGone`).

The two may overlap for a moment, as two windows may: the receiver answers a repeat from what it stored, and a note that is wanted now is claimed first.
A window that sees two machines with that host's id (`same-id`) holds the phone service back too, because the phone service may be connected to only
one of them and could not tell that it is the wrong one. It carries messages, answers and settings under this one rule, and nothing to or from a host whose BeagleTerm is too old for `delivery.*`.

It proves itself. "I am a remote window" is only a claim, so it opens nothing here. The window on the user's computer makes a random key
(`courier-key` in its data directory, readable by the user only). It tells each host it connects to the hash of a proof made from that key for that
host's id (`delivery.courier {phone}`), which a daemon takes from the window only. The phone service runs on the same computer, reads the same file and
shows each host its proof (`CourierProof`). So:

- a remote window without the proof, or with one for another host, is refused, and so is any connection that has shown a terminal's token, with the proof or without;
- a host never sees the key, and cannot use the proof it was shown on another host;
- the proof gives the `delivery.*` calls and nothing else: no `msg.relay`, and none of what only the window may do;
- no paired phone can make these calls: its messages pass the device gate, which knows none of them;
- a phone service on a computer whose window never connected to a host carries nothing there.

The limit is the one the window has: a program of the same user on that computer can read the key file.

**A copied disk.** A cloned machine has the same host id. A window connected to both sees two daemons with one id and carries nothing to or from
either. Both put a question in the Inbox, with a button that gives that machine an id of its own. What waits there is then sent
under the new id. A message sent to one of the two meanwhile is kept under that machine's name, and goes to that machine whichever of them gets the new id. Both disks may hold the same waiting message, so a receiver knows a message by its own random id, whichever host brings it.

**Who may carry.** Every `delivery.*` call, and `msg.relay`, is taken only from the window on this computer, and `delivery.*` also from the phone service. The sending host's
id and the sender's name are the courier's word, so a connection that shows a terminal's token is refused (`not-window`), even
when its first request also declares itself a window. The text stays another agent's message and has no authority from the user.

**Bounds.** 500 waiting messages per host, 5 000 and 32 M characters in all; the newest is refused (`host-full`,
`outbox-full`) and none is put out for it. Settled rows go after 7 days or past 2 000, once their sender has been told.

Mailbox only (`remote-typed`), one recipient. A refusal is a word from `MessageRpcHandler.RemoteReasons`, never a window's
free text. `msg.status` asks the other host whether a delivered message was read, when a window can reach it. A daemon from before
this still hands its sends to the window as `msg.forwardRequested {op: "send"}`.
`msg.directory {allHosts: true}` (`bctl msg peers`, `process_list all_hosts`) asks the window for
every host's directory: `{hosts: [{host, label, self, processes | reason}]}`. The asking host's own
rows come from itself (with `you`). With no window it lists this host alone, with `note: "no-window"`.

### Answers and settings

The user can answer a question, rename a desktop or pin a project of a host that is away. The daemon on the computer they are at saves it
(`delivery.give`), and the couriers above carry it when the host is back. The list is fixed (`DeliveryKinds`). The daemon that saves an item checks the kind,
and so does the one that receives it, so a courier cannot name another:

| kind | from the window | from a phone |
|---|---|---|
| `answer`: to a question in the Inbox, a notice's or a page's | yes | yes, if it may answer |
| `setting.desktop-name` | yes | no |
| `setting.project-pin` | yes | no |

**Everything else is refused while its host is away**, with "Not sent: … is away", and what the user typed or chose stays on the screen. That is every
question that must be seen as it stands now or that allows something: a permission prompt in a chat, a program's own question, an edit
offer, a question of BeagleTerm itself (a secret, a takeover), a page that a program draws, one part of an answer. It is also what a chat may
do, review rules, and reading or clearing a notice. The host refuses these as well: an answer that was kept and names such a page is not given
(`only-live`), whatever the computer that kept it allowed.

**An answer is given once, to the question it was given for.** It names the question and the version the user read. The host that
asked decides, through the code a live answer takes: if the question was answered, changed, dismissed or taken back meanwhile, the answer is too late,
and the user is told why. It saves what became of the answer in the commit that gives it, and says the same to a repeat. A live answer carries an id too (`answerId`),
so one whose reply was lost is saved under that id and is not given twice.

**No clock decides about a setting.** The change names the value the user saw, and the host applies it only while its value is still
that one. Else the host's value stays and the user is told. A later change to the same setting replaces one that no courier had, and then also
names what the user saw before that one, because the host still has it. A change that a courier had stays and goes first. The later one then names
only the value that the earlier one chose: if the host has the older value again by then, somebody there set it on purpose, and it stays.

**Where it stands.** Every window and the phone see the list (`delivery.given`, `delivery.givenChanged`): waiting, being handed over, may have arrived,
and how it ended. A question with an answer under way asks nobody, and a second answer to it is refused (`already-waiting`). If it was answered on two
computers, the host takes one and the other is told that it was answered elsewhere. What did not arrive is in the Inbox as well, also when no window
was open: as a notice of this computer, which every window shows, with or without a terminal on it. It waits 90 days, as a message does. If the host is connected and its BeagleTerm is too old for answers and settings (`given` in the
reply to `delivery.courier`), they stay here and the user reads that they wait for an update there (`needsUpdate`).

**Taking it back** (`delivery.takeBack`) works until a courier has had it. A courier claims an item before it hands it over, so the user is never told
"taken back" of one the host applies; they are told that it is being handed over.

**A text that looks like it holds a secret** is not saved and not changed. It stays in the box, with the reason.

**Phones.** An answer keeps the device it came from. Removing the device takes back what it has waiting (`delivery.cancelDevice`), and one that arrives from it later is refused.

The models are `outbox-answer` and `outbox-setting` (`docs/states`).

## Delivery to an agent without typing

A mailbox message reaches an agent only when the agent reads it. The beagleterm plugin's Claude Code
hooks (`hooks/hooks.json`, `bctl msg hook <event>`) do that reading for the agent:
`SessionStart`, `UserPromptSubmit` and `PostToolUse` add unread mail as `additionalContext`, and `Stop`
blocks with the mail as its `reason`. Each hook peeks `msg.recv {render: "agent"}`, prints the output,
and only then acks those ids with `via: "hook"` (at least once). The framing is the daemon's
(`AgentMessageFraming`): a preamble stating the message carries no user authority, then one
`<beagleterm-message>` element per message whose attributes are what the daemon proved (`from`,
`from-host`, `from-process`, `verified`, `label … (claimed)`). A body cannot close or open the element.

Receipts: `msg.status {ids}` answers per recipient `queued`, `read` (`via` recv, ack, hook, socket) or
`dropped` (the recipient exited with it unread), and `unknown` past the 4096-message receipt window.
Only the sender may ask (its token's process, or anyone for an unproven client sender), or the window.
An ack emits `message.read`.

An experimental push into Claude Code's own inbox socket is off by default (`BEAGLE_CC_SOCKET=on`);
see [deliver-to-agent.md](../guides/deliver-to-agent.md) for what it is and why it is off.
