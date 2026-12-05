# Read-only terminals fed from a stream

`beaglectl term create --readonly --from-stdin` makes a terminal that runs nothing and shows what is
piped into it. It exists so a tool that already owns some processes (agnt's dev servers) can give each
one its own BeagleTerm pane without a shell and a monitor process per pane.

    npm run dev 2>&1 | beaglectl term create --readonly --from-stdin --title web --desktop Dev

The command prints one JSON line (the `process.createReadonly` reply, below), then streams stdin into the
terminal until EOF.

## What it is

A daemon-owned process entry with a screen and no child: a `ManagedProcess` over a `FeedConnection`
instead of a PTY. The fed bytes go through the same `PtyOutputPump` as any program's output, so:

- `term list` / `process.listActivity` lists it (`readonly: true`, and `ended: true` once its feed ended);
  `process.list` and `process.unplaced` carry `readonly` too.
- `term read`, `term watch`, the activity classifier and the dock work unchanged.
- A window that shows it attaches like any terminal, and attach and reattach paint the CURRENT screen
  (`PtyScreen`), not a replay. Bytes fed before anyone attached are on that screen.
- Process tokens and leased secrets in the stream are masked where output enters the daemon
  (`SecretRedactor`, `ProcessTokens.Redaction.cs`), before the ring, the screen and every observer.

Nothing can write to it. `TerminalInputWriter` refuses every input with `read-only` before any policy
check — the user's window, `term send`, `msg send --typed`, tmux `send-keys`, the mailbox ping — and the
connection's input stream refuses as a backstop. A `process.input` request is answered `read-only`.

## In the window

`process:activity` carries `readonly: true` (and `ended: true` once the feed has ended) for these
terminals — announced before the terminal draws anything — and the placement and Unplaced rows carry
`readonly` too. The window keeps that word in `readonly-terminals.svelte.ts` and:

- marks the block's header `read-only`, or `feed ended` once the feeder is done;
- draws the cursor as a still underline that vanishes when unfocused;
- sends nothing at all from the terminal (keys, pastes, xterm's own replies to queries in the feed), and
  answers a key the user typed with one brief hint on the block ("input is not sent anywhere") — one per
  terminal while keys keep coming, never a toast per key.

## Known after a restart: the reserved tag

Every read-only terminal carries the tag `beagle:readonly`, set by the daemon and refused from every client
(`process.tag` cannot add or remove it, `clear` leaves it, `process.spawn`/`createReadonly` cannot pass it).
Tags are mirrored onto the desktop row bound to the process, and the row outlives the daemon, so restore
knows a tombstoned tile was read-only after the daemon that fed it is gone. A row's recorded copy is never
inherited by a real process bound to it later (`AdoptRecordedTags`).

## Wire

Both methods are on the session-server socket (JSON-RPC, one object per line), like `process.spawn`.

`process.createReadonly {sessionManagerId, title?, cols?, rows?, onEnd?, desktop?, tags?}`

- `sessionManagerId`: any session manager on the daemon; `beaglectl` uses `sm.connect {connectionKind:
  "local", sessionKey: "beaglectl-cli"}`, the same one `op start` uses.
- `cols` / `rows`: the screen's size, default 120x40. A window that shows it may resize it.
- `onEnd`: `"keep"` (default) or `"close"` — see Ending.
- `desktop`: a desktop reference (name, id or id prefix). The windows are asked to show the terminal there
  (`desktop.placeRequested`, resolved by the GUI like `desktop focus`); without it the terminal waits in
  the dock's Unplaced list, from which the user can show it.
- Reply: `{processId, sessionManagerId, command, title, readonly: true, onEnd, paneId, placeRequested?}`;
  `placeRequested` is how many windows were asked (0: none open).
- Refusals (`data.reason`): `too-many` (256 live read-only terminals per daemon), `bad-on-end`,
  `bad-tags`, `stopping`, and `sm.*`'s session-manager-not-found.

`process.feed {processId, data?, eof?}`

- `data`: base64, at most 32 KiB decoded (`FeedConnection.MaxChunkBytes`). `eof: true` ends the feed after
  this chunk (data may be omitted).
- Reply: `{processId, accepted, ended}`, sent once the chunk is taken. Send the next chunk after the reply.
- Refusals (`data.reason`): `not-found`, `not-readonly` (a real terminal: use `process.input`),
  `not-feeder`, `too-large`, `bad-input` (not base64), `ended`.

## Flow control and bounds

A chunk is taken only while fewer than 256 KiB (`FeedConnection.PauseBytes`) are waiting for the
terminal's read loop; otherwise the reply waits (the RPC heartbeat keeps the caller's deadline alive). The
read loop waits in turn for a window that stops acknowledging output, so a feeder that floods is slowed to
the speed the terminal is drawn and the daemon holds at most `PauseBytes + MaxChunkBytes` per terminal,
plus the ring every terminal has. Feeds for one terminal run on their own dispatch chain (`feed:<id>`), so
a throttled feed never holds that terminal's attach or kill, and pipelined feeds are bounded by the
dispatcher's per-key queue.

## Who may feed

Only the creator: the connection that called `process.createReadonly`, or a caller whose
`BEAGLE_PROCESS_TOKEN` proves it is the terminal that created it (security requirement 6 — a claimed id
counts for nothing). Anyone else is `not-feeder`.

There is no separate "feed this terminal by id" verb in `beaglectl`: a feed belongs to its creating
connection's lifetime (see Ending), so a second command could only feed while the first still runs. A tool
that wants several feeds keeps one connection and feeds them all over it, as agnt's daemon would.

## Ending

When the creating connection goes away, or a feed carries `eof`, the feed ends:

- `onEnd: "keep"` (default; `beaglectl`'s `--keep`): the terminal stays, live, with its final screen. It
  reads `idle` with evidence `feed ended`, is never reaped, and goes when someone closes it (`term kill
  <id>` / `process.kill`, or closing its tile; the usual ownership rules apply).
- `onEnd: "close"` (`--close-on-eof`): it exits with code 0 once every byte it was sent is on its screen,
  and is then an exited terminal like any other (reported, kept for the retention window, reaped).

`process.kill` ends it at once (exit 143).

## Limits

- It lives in the daemon's memory. A daemon restart loses it. A desktop that showed it gets a tombstone
  saying the feed ended with the daemon restart, with Dismiss and no Restart or Resume: there is nothing
  to re-run (its recorded command is its title), and its feeder owns it — a feeder that streams again
  makes a new terminal.
- The reserved tag reaches a desktop row through the daemon that owns both. A read-only terminal on one
  host shown on a desktop another host owns is marked live, but its row carries no tag, so after a restart
  it would offer Restart like any tile.
- No MCP tool: an agent has no byte stream to pipe through a tool call. It can run the CLI from its shell.
