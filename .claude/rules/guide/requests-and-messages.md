---
paths:
  - "src/BeagleTerm.Frontend/src/lib/stores/rpc.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/messages.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/late-delivery.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/send-refusals.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/early-execution-events.ts"
  - "src/BeagleTerm/App/GuiRequest*.cs"
  - "src/BeagleTerm/App/MessageDispatcher.cs"
  - "src/BeagleTerm/App/WebSocketTransport.cs"
  - "src/BeagleTerm/App/Handlers/RequestIds.cs"
  - "src/BeagleTerm/App/Handlers/MessageSender.cs"
  - "src/BeagleTerm/App/Handlers/CorrelationTuple.cs"
  - "src/BeagleTerm/App/Handlers/SerialChain.cs"
  - "src/BeagleTerm/Pty/Transport/SessionBridge.cs"
  - "src/BeagleTerm.SessionServer/ClientDispatchScheduler.cs"
  - "src/BeagleTerm.SessionServer/ClientRequestCancellations.cs"
  - "src/BeagleTerm.SessionServer/DispatchOrdering.cs"
  - "src/BeagleTerm.SessionServer/RequestProgress.cs"
  - "src/BeagleTerm.SessionServer/*RpcHandler.cs"
---

# Requests, messages and dispatch

**Deadlines are on silence, not duration.** A request that is slow must never be reported as a
request that is dead. The daemon heartbeats `$/progress` for every in-flight request
(`RequestProgress`, wrapping `SessionServer.DispatchAsync` — generic, so it covers every method) and
`SessionBridge` restarts that request's deadline on each tick. The GUI→frontend hop is the same
shape and equally generic: `GuiRequestProgress`, wrapping `MessageDispatcher.HandleMessageAsync`,
ticks `rpc:progress` for every message that carries a correlation id, and `lib/stores/rpc.ts`
restarts on it. Both hops are needed: they are separate wires with separate deadlines, and the
frontend would otherwise fail a request underneath a bridge that was waiting patiently.

Dispatch used to be **sequential per client**, so one slow handler stalled everything behind it —
which is why a ~10s cold `sm.connect` surfaced as a timed-out `htop`, an empty command history,
and an `ls` that appeared to do nothing. Since `ClientDispatchScheduler` (commit 6bab3c6) requests
are grouped by **ordering key** (`DispatchOrdering.KeyFor`): one serial chain per stream — a PTY,
a session's command queue, one agent conversation, one `db.*` connection — and no chain at all for
requests that own no stream, which run immediately. A stuck agent turn now blocks exactly one
conversation. The consequence for new RPCs: a method that touches per-client mutable state MUST
declare an ordering key, or two of its requests will race on that state; a method that is
stateless must return null so it is not queued behind an unrelated stream. Raising a fixed
deadline only moves the cliff either way. If you add a long-running RPC, the heartbeat already
covers it; if you add a *new wire*, carry the heartbeat across it.

**The frontend↔GUI hop has one request/response layer: `lib/stores/rpc.ts`.** The bus underneath it
(`messages.ts`) is fire-and-forget pub/sub, which is right for output streams and wrong for the
majority of traffic, which is requests expecting exactly one answer. Every feature used to
re-implement the matching, and the versions disagreed in ways that were defects rather than style:
`db:*` had no deadline at all, `sm:connect`'s Promise had **no rejection path** so a lost reply hung
the caller forever, `profile:detect-wsl` resolved on any reply so two concurrent calls swapped
answers, `profile:delete` rolled back on any unrelated `profile:error`, and nothing failed fast when
the transport dropped. `request()` / `tryRequest()` mint the correlation id, budget silence, settle
on disconnect, and honour an `AbortSignal`; `silenceDeadline()` gives the same deadline semantics to
the two call sites that legitimately keep their own pending bookkeeping (the file tree keys requests
by path so it can cancel a collapsed directory's listing; PTY creation binds a stream, not a reply).
Backend replies go through `RequestIds` + `MessageSender.Reply/ReplyError`, so every reply echoes
every id the request carried. See `.claude/rules/correlation-ids.md`.

**What may reach the backend late has one owner: `lib/stores/late-delivery.ts`.** With the page's
link down, `send()` holds a message only if its type is in `LATE_SAFE` (state, reads, watches, and
requests whose waiting caller withdraws them); everything else is refused at once, never replayed,
and a type nobody listed is refused. The hold used to take everything with no age limit, so a page on
a computer that slept typed and killed hours later. `send()` returns the outcome, `rpc.ts` settles
its caller with it, senders that listen for an error get the one the backend would have sent
(`code: 'link-down'`), and `send-refusals.ts` tells the user. The 1001st held message is `full`,
reported to its caller; nothing already held is dropped. Before the first connect everything is held.
Add a line for a new type only if delivering it hours later does what the user would still want.

**An abort travels all three hops.** Aborting a sent `rpc.ts` request also sends
`rpc:cancel {correlationId}`; the GUI dispatcher cancels that message's ambient
`GuiRequestCancellation.Token`; a handler that passes it to the bridge makes `SessionBridge` send
`$/cancelRequest {id}`; and the daemon (`ClientRequestCancellations`) cancels the handler token of a
request whose method `DispatchOrdering.IsCancellable` lists — skipped if still queued (the chain's
order is kept), stopped if running. Most that opt in are reads
the user has typed past: a superseded completion used to run `TabExpansion2` to the end on the session's
runspace and chain, and the command typed next waited for it (2.1s → 0.09s measured). Never list a mutating method — a cancel can land
anywhere in its handler. `git.fetch` and `git.push` are listed because git leaves each ref moved or not moved, and
`GitServiceBase` removes what a download left; the panel says that the remote may have a cancelled push. `git.pull` is
not: it merges, so the panel fetches first and cancels only that. A handler token can now be a single request's, which is why
`ServerClient` applies the caller's token to the write-lock wait and never to the write itself.

**A command's output can arrive before the frame that says which pane it belongs to.** `sm:exec`
is answered over two paths nothing orders: the daemon's reply, which the backend awaits and then
announces as `sm:exec:started` (execution id → pane), and the daemon's `sm.output` / `sm.object` /
`sm.complete` notifications, forwarded as they are read. A command that answers at once on a warm
session has rows on the wire first — measured on SSH: the object 7ms after the request, about one
`Get-Location` in ten — and the handlers dropped any frame whose execution id was unmapped, so the
block showed a green tick and "(no output)". `early-execution-events.ts` holds such frames and
`sm:exec:started` replays them in order; held ids are bounded and aged out, because the bus is a
broadcast and another window's executions are never claimed here. This is what several
"(no output)" E2E failures were (SSH password / passphrase, the SC stale-binary upgrade) — it reads
as a connect or rebind problem and is neither. To see it, log the WebSocket frames from the test
(`page.on('websocket')`) and compare the order of `sm:object` and `sm:exec:started`.

**Two ids named alike, meaning opposite things.** `correlationId` identifies one in-flight request
and dies with its reply. `CorrelationTuple` (`sessionId` + `executionId`) identifies the *origin* of
an unsolicited notification and has a lifetime. Do not merge them. Separately, `sessionId` and
`sessionManagerId` are genuinely confused on the wire — `git:*`, `db:*` and `file:*` call a
session-manager id `sessionId` — which is why `RequestIds.RoutingSessionId` exists: a handler that
reads one field and ignores the other silently runs a request that named its session against the
local default.

**WebSocket sends.** `WebSocketTransport` serializes per-client through a **bounded outbound
`Channel<string>` drained by one writer task** — the only caller of `SendAsync`. `Send()`
enqueues without blocking. This supersedes an earlier `SemaphoreSlim` approach; do not
reintroduce it. The CLR allows one outstanding `SendAsync` per socket, and racing it
silently drops messages (classically `ps.complete`).

- **No disk I/O on a hot path or under a lock other work needs.** When another process saturated the
  disk the window froze: the daemon's `ServerLog` flushed every line on the caller's thread inside one
  process-wide lock, so one slow flush held every request that logged. Both logs are now a bounded
  queue drained by one writer (drops counted in a `[LogQueue] N line(s) dropped` line; `ServerLog.Flush`
  is bounded at exit and on a crash), `TerminalNameMemory` saves behind the activity tick, and the GUI's
  `ui:pref:*` / `profile:*` / `history:*` run on a `SerialChain` off the transport read thread.
  `SlowDiskTests` pins it with a stream that blocks until released — a reply must arrive while the
  write is still stuck. New store writes follow the same shape: update memory, persist from a writer.
  Debug logs keep the newest 10 runs plus a week (64 MB ceiling), so `[UiProbe]` stalls from a few
  days ago survive a day of restarts; `server.log` rotates at 5 MB with one `.1` backup.
