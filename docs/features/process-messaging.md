# Process messaging: enumerate and message the daemon's processes

Agents and scripts running in BeagleTerm terminals (Claude Code teammates in panes, other CLIs, people)
can list every process a session-server daemon owns and send each other messages. This works through
the CLI (`beaglectl msg …`), the fake tmux (`tmux list-panes -a`, `tmux send-message`, `tmux wait-for`)
and MCP tools (`process_list`, `message_send`, `message_read`, `message_ack`).

Scope: the processes of **one daemon** (one host). See the end of this note for how cross-host routing
would work.

## Where it lives

The daemon is the source of truth (`tmux-architecture`). Mailboxes live in the daemon, so they survive
GUI reloads and reconnects. They are held **in memory only** and do **not** survive a daemon restart.

| Piece | File |
|---|---|
| Mailbox store (bounded, FIFO, waiters) | `src/BeagleTerm.SessionServer/ProcessMailboxes.cs` |
| `wait-for` channels | `src/BeagleTerm.SessionServer/WaitChannels.cs` |
| `msg.*` RPCs (directory, send, recv, ack, channels) | `src/BeagleTerm.SessionServer/MessageRpcHandler.cs` |
| GUI forwarding of `process.message` | `src/BeagleTerm/App/Handlers/ProcessHandler.cs` (router map) |
| Frontend record of received messages | `src/BeagleTerm.Frontend/src/lib/stores/process-messages.svelte.ts` |
| CLI | `tools/beaglectl/msg.go` |
| tmux extension | `tools/beaglectl/tmux_msg.go` |
| MCP tools | `tools/beaglectl/msg_mcp.go` |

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
| an array of the above | the union, without duplicates |

An address containing `/` is reserved for a host part (`devbox/%4`). v1 refuses it with
`reason: "remote-address"`.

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

### `msg.send {to?, text, mode?, from?, replyTo?, thread?, interrupt?, submit?, force?, retryOf?}`

Returns `{messageId, thread, from, results: [{address, processId, delivered, mode, reason?, state?, holderClientId?}]}`.

- `mode`: `mailbox` (default) or `typed`.
- `from`: the sender's own process id or pane id. It must name a live process of this daemon, or the
  send is refused with `reason: "no-sender"`. Leave it out and the sender is anonymous
  (`client:<clientId>`), which cannot be replied to.
- `replyTo`: a message id. The reply joins that message's thread. If `to` is left out, the reply goes
  to the original sender.
- `thread`: an explicit thread id. It defaults to the replied-to message's thread, else to the new
  message's own id.
- `retryOf`: a message id this same client sent earlier. The retry reuses that message's id and thread.
  This is how the CLI re-sends to recipients that refused on ownership without minting a second id.

Whole-request errors use `InvalidParams` with a `reason`: `bad-text`, `too-large`, `bad-mode`,
`no-sender`, `no-recipient`, `ambiguous` (`candidates`), `remote-address`, `too-many-recipients`.

Refusals for one recipient appear in `results[].reason` and do not fail the request:

| `reason` | Means |
|---|---|
| `mailbox-full` | that mailbox already holds the maximum |
| `store-full` | the daemon's total message budget is used up |
| `no-terminal` | `typed` mode, but the target is a pipes process |
| `busy` | `typed` mode, and the target is `working` or `unknown` (`state` says which), with no `interrupt` |
| `held` | `typed` mode, and another client holds the terminal (`holderClientId`) |
| `exited` | the target exited during delivery |

### `msg.recv {as, max?, waitMs?, peek?}`

Returns `{address, messages: [...], remaining}`.

- Without `peek`, the returned messages are removed: at-most-once.
- With `peek: true`, nothing is removed. Pair it with `msg.ack` for at-least-once delivery.
- `waitMs` (at most 600 000) long-polls until at least one message is present.
- `max` defaults to 50 and is at most 100.

### `msg.ack {as, ids? | all?}`

Returns `{acked, remaining}`. It removes the named messages, or all of them.

### `msg.signal {channel}`, `msg.waitFor {channel, waitMs?}`, `msg.lock {channel, waitMs?}`, `msg.unlock {channel}`

These carry tmux `wait-for` semantics (see below).

### Notification `process.message`

Sent to the window holding each recipient. It is forwarded to the frontend as `process:message`. The
payload is `{messageId, thread, replyTo, mode, from, to, toProcessId, text, sentAt}`. The sender's own
connection is never notified.

## Delivery semantics

**mailbox**: queued per recipient address, FIFO in daemon arrival order. Messages from one sender are
also kept in order: `msg.send` is ordered per sender (see ordering keys). A reader takes messages with
`recv` (consume) or `peek` + `ack`. A message lives until it is read, until its address stops resolving
to a live process (pruned lazily on the next `msg.*` call), or until the daemon exits. Nothing is
written to disk.

**typed**: the daemon writes a single line into the target's PTY:

    [from %3 lead | m12 re m9] the message text⏎

Rules for typed delivery:

- The text is made single-line. CR, LF and TAB become spaces, and every other control character
  (C0, DEL, C1) is removed, so a message cannot inject escape sequences or Ctrl-C into another
  program. Use mailbox delivery for multi-line content.
- Enter is pressed unless `submit: false`.
- It is refused unless the target is `idle` or `needs-input`, so a message never lands in the middle of
  a running command. `interrupt: true` overrides this.
- It is meant for agent TUIs (Claude Code's input box). In a plain shell the line runs as a command,
  and an unrecognised shell reads as `unknown`, so it is refused without `interrupt`.
- It respects `OwnershipGuard`: a terminal held by another window refuses with `holderClientId`.
  `force` takes a holder id or an array of them, so naming the holder overrides. The CLI and the MCP
  tools retry once with `force` set to the refusing holders and `retryOf` set, the same rule
  `tmux send-keys` follows. The sender named the target, and that is the intent the guard asks for.
- "Delivered" means the bytes reached the PTY, not that anything read them.

Mailbox delivery reaches anything that runs `beaglectl`. Typed delivery reaches anything that reads its
own terminal. If you cannot tell which kind of reader the target is, use mailbox delivery and tell it to
look (one typed line: "check your BeagleTerm mailbox").

## Bounds (checked before anything is stored)

| Bound | Value |
|---|---|
| mailbox message text | 16 384 chars |
| typed text | 4 096 chars after sanitising |
| messages per mailbox | 256 (`mailbox-full`) |
| mailboxes | 1 024 |
| total text held | 4 Mi chars (`store-full`) |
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
  `msg.lock`, `msg.unlock`. A long-poll must never block another request, and the store is thread-safe.

## Trust model

The daemon's socket is per-user (owner-only permissions), so any process of that user can call any
`msg.*` method. The daemon cannot tell which of its terminals a socket connection came from.
Consequences:

- `from` is a **claim**. The daemon checks that it names a live process and records the true
  connection beside it (`fromClientId`), but a hostile local process can claim any pane.
- The CLI never lets a caller choose `from` when it runs inside a BeagleTerm terminal. It always sends
  `BEAGLE_PROCESS_ID`, else `$TMUX_PANE`, and refuses `--from` there. `--from` and `--as` exist only for
  a caller outside any terminal. So an honest agent cannot spoof by accident, and the CLI does not offer
  a way to do it on purpose.
- Likewise, any process of the user can read any mailbox over raw RPC. Mailboxes are for coordination
  between your own agents, not a confidentiality boundary.
- Possible hardening, not built: on Linux, take the connecting pid from `SO_PEERCRED` and walk its
  parents to the PTY child the daemon spawned. That would turn `from` from a claim into a fact.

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

The tools are `process_list`, `message_send` (`mode`, `to`, `text`, `reply_to`, `interrupt`, `submit`),
`message_read` (`wait_seconds`, `peek`, `max`) and `message_ack`. Broadcast is `message_send` with
`to: "@N"` or `"*"`, not a separate tool. The descriptions tell the agent when to choose `typed`
(the target reads only its TUI) and when to choose `mailbox` (the default: it does not interrupt and
survives until read). The MCP server finds its identity from its own environment
(`BEAGLE_PROCESS_ID` / `TMUX_PANE`), like the CLI.

## Cross-host (not in v1): how it would be added

Addresses gain a host part, `<host>/<local>`, where `<host>` is a connection key the GUI backend
already uses (`TransportConfig.ConnectionKey`, e.g. `wsl:Ubuntu`, `user@devbox:22`). The local part
grammar is unchanged.

1. `beaglectl --host` already selects which daemon to dial. Enumerating several hosts means calling
   `msg.directory` on each daemon and prefixing the rows' addresses. No daemon change is needed.
2. Cross-host **send**: the GUI backend, which holds a bridge to every daemon, gets a relay
   (`msg:send` on the frontend hop, or a `msg.relay` RPC the local daemon forwards up to the GUI).
   It splits the host part off, calls `msg.send` on the target daemon with the local part, and stamps
   `from` with the origin host. The sender record gets an `originHost` field. A daemon's mailbox format
   and the `from` liveness check stay per-host, since a remote sender is checked by its own daemon
   before relaying.
3. A reply to a relayed message carries the origin host in `from.address`, so `replyTo` routes back
   through the same relay.

v1 already refuses `/` in an address, so adding hosts later changes no existing meaning.
