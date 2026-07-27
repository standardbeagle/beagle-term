# Background Process State — Migration to the Session Server

Status: **Plan** (task 1jjtA1SbOiJz). Unblocks OPknmZKPZ61q (move pure DTOs into Core).

## Why

Per the tmux architecture (`.claude/rules/tmux-architecture.md`), all session state must
live on the session server so it survives GUI restart / VPN drop and, for remote
workspaces, reflects the **remote** host. Background process execution + output history is
one of the three remaining GUI-owned pieces (alongside desktop layout — now migrated — and
execution history). Today it lives entirely in the GUI:

- `src/BeagleTerm/PowerShell/BackgroundProcessManager.cs` — owns `BackgroundProcess`
  instances, per-process output buffers, and `ProcessAdded` / `ProcessCompleted` /
  `OutputReceived` events.
- DTOs in the same file: `BackgroundProcess`, `TerminalOutput` (+ `TextOutput` /
  `ObjectOutput` / `ErrorOutput` / `WidgetOutput`), `WidgetData`.
- GUI message surface: `BackgroundExecutionHandler` (`background:execute`, `background:list`,
  `background:getOutput`, `background:kill`, `background:remove`) and `EventBridge` wiring.

Consequence today: a `&`-backgrounded command on a WSL/SSH workspace runs and is tracked on
the **Windows GUI**, not the remote host, and its output history is lost if the GUI dies —
exactly what tmux-architecture forbids. This also blocks the capability-plane epic
(`2026-06-02-capability-plane-design.md`), which wants feature logic in server-side RPC
handlers with the GUI as a thin renderer.

## Target

Background execution becomes server-owned, mirroring how PTY (`session.*`) and PowerShell
(`ps.*` / `sm.*`) sessions already work on the daemon:

- The daemon owns a `BackgroundExecutionService` per `SessionManagerInstance` (the runspace
  that runs the command is already server-side; the queue/gate landed in cOiP03dM6LGN).
- Output history + lifecycle live on the server and survive reconnect (per-connection
  persistence; detach/reattach like PTY).
- The GUI attaches and renders `background:*` notifications; it owns no authoritative state.
- Remote `/commands` use remote resources (session-bridge-first rule): a backgrounded
  command on a workspace runs and is tracked on that workspace's daemon.

## Steps (phased, each independently shippable)

1. **DTOs to Core (OPknmZKPZ61q).** Move the pure records — `BackgroundProcess` (as a plain
   state record, no event surface), `TerminalOutput` + variants, `WidgetData` — into
   `BeagleTerm.Core` (namespace `BeagleTerm.PowerShell`, matching `EnvironmentInfo`). Leave
   `BackgroundProcessManager`'s event routing in the GUI for now. This is a compile-only,
   behavior-preserving move and is the prerequisite for both sides to share the contract.

2. **Server-side service.** Add `BackgroundExecutionService` to `BeagleTerm.SessionServer`,
   owned by `SessionManagerInstance`, reusing the existing per-session exec gate. It records
   `BackgroundProcess` state + a bounded output buffer (mirror `ManagedProcess`'s buffer +
   replay-on-attach pattern).

3. **RPC surface.** Add `bg.*` handlers on the daemon (`bg.execute`, `bg.list`,
   `bg.getOutput`, `bg.kill`, `bg.remove`) routed through the session bridge, with
   `bg.added` / `bg.output` / `bg.completed` notifications **scoped to the owning client**
   (apply the per-connection isolation pattern from sLHBSwaEbOmv from day one — owner map +
   `CleanupClient`, no broadcast).

4. **GUI thin-renderer.** Repoint `BackgroundExecutionHandler` / `EventBridge` at the bridge
   RPCs instead of the local `BackgroundProcessManager`. Delete the GUI-side manager once no
   caller remains (replace-and-remove, no fallback).

5. **Durability + reconcile.** Persist background-process metadata in `SessionStore` (as
   desktop layout now is) and surface alive/exited on `sm.connect` reconcile so a reattaching
   GUI rebuilds the list.

## Ordering & dependencies

- Step 1 (DTOs → Core) can land now; it is OPknmZKPZ61q.
- Steps 2–4 should follow **LocalSessionBridge unification** (in progress) so local and remote
  share the same bridge path — otherwise local backgrounding would need a parallel code path,
  re-introducing the dual-source-of-truth this migration removes.
- Notification scoping (step 3) must use the owner-scoped routing established in
  sLHBSwaEbOmv; do not reintroduce broadcast-to-all.

## Risks

- Output-buffer growth: bound the per-process buffer (drop-oldest with a logged high-water
  mark) as `WebSocketTransport`/`ManagedProcess` already do; never silently truncate.
- Widget DTOs (`WidgetData`) carry `Dictionary<string, object?>`; ensure they round-trip
  through JSON-RPC (the GUI already serializes widget payloads, so the shape is proven).
- Keep `bg.*` notifications executionId-stamped (as ps.* now are, cOiP03dM6LGN) so overlapping
  backgrounded commands are attributable.
