---
paths:
  - "src/BeagleTerm/App/Handlers/DesktopShutdown.cs"
  - "src/BeagleTerm/App/Handlers/DesktopWorkFacts.cs"
  - "src/BeagleTerm/App/Handlers/SmHandler.cs"
  - "src/BeagleTerm.SessionServer/DesktopWorkStop.cs"
  - "src/BeagleTerm.SessionServer/OwnHostProof.cs"
  - "src/BeagleTerm.SessionServer/SessionManagerStopRule.cs"
  - "src/BeagleTerm.SessionServer/SmRpcHandler*.cs"
  - "src/BeagleTerm.Services/Layout/DesktopStopNames.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop-shared.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/desktop-shutdown.ts"
---

# Closing and shutting down

**Closing a desktop detaches it; shutting one down ends its work.** They are separate acts, for the
same reason Disconnect and Close are separate on a widget panel. Closing a tab used to DELETE the
desktop while its sessions kept running in the daemon — work you could then neither see nor stop.
Now `desktop:close` sets `detached_at`: the desktop keeps its processes, attachments and layout,
stops being a tab, and appears in the sidebar's Detached list, from which `desktop:reattach` brings
it back whole. The reattach is answered with `desktop:reattached` — that one desktop in the
`desktop:restored` shape — and the frontend renders it through the same restore path a reload
uses, scoped to that desktop (`renderRestoredLayout(..., { only })`). **Nothing in the frontend
consumes the `desktop:layout` broadcast**; every layout mutation is optimistic-local plus a
granular command, so a mutation that needs the backend's contents (reattach does: processes,
attachments, transcript) must get an explicit reply. Reattach was silently broken for as long as
it relied on the broadcast — the Detached entry vanished and no tab appeared.

**The daemon's `desktop.shutdown` ends the work its rows record on its own host, then forgets them**
(`DesktopWorkStop`). It used to forget the rows only, trusting the caller to have stopped the work
— true of the GUI, false of `bctl desktop shutdown` and the MCP `desktop_shutdown`, which left
every terminal, shell and chat running with no tab, no Detached entry and nothing pointing at it.
What it names is `DesktopStopNames` (`BeagleTerm.Services/Layout`), the one copy the GUI's
`DesktopShutdown` also asks: the desktop's daemon process ids, inline-PTY and `/claude` attachment
ids, and the shells its own tabs own (`OwnsItsShell`, `ShellKey`). It stops through the stop RPCs'
own code — `SmRpcHandler.StopAsync` (the body of `sm.stop`) and `acp.close`'s teardown
(`CloseIfHeldAsync`); a legacy `copilot` row has nothing running and counts as stopped — so what the stop rule keeps for another desktop
is kept, reported as `keptForOtherDesktops`, and does not hold this desktop's rows. A record is
ended only when the daemon can show it is its own: live here, stamped with this daemon's instance
id, or, on the local daemon, naming no remote host. Anything else — a WSL tab on a Windows desktop,
a remote daemon's record after a restart — counts only if the caller says it ended it (`stopped`),
otherwise it is a failure. Any failure keeps the desktop and the error's `data.failures` names each
record and why; rows are never forgotten for work that may still run. `expected` (what the caller
saw) is honoured by REFUSING (`reason: changed`) before anything stops when the desktop has gained
a process or session since — ending work nobody saw is the unsafe side — and the forget is guarded
again by the snapshot that was stopped. A terminal started a moment before may have no row yet: the daemon goes by its own
notes (`TileStarts`), a tile's process (`startOf`) and an inline terminal's console (`ownerProcessId` on `process.spawn`, dropped
once the window records it), and asks again just before the rows go (`desktop-shutdown-race.kdl`). Only for a desktop this daemon owns: an inline terminal on
another host than its desktop's is known by its row alone. `force: true` forgets rows without stopping (the GUI's
confirmed force, and the test reset's `ClearAsync`). The per-client `OwnershipGuard` is not asked:
the daemon's own record names the work, and the windows showing it are told by `desktop.changed`.

**What remains in the GUI, and why — only what the owner cannot reach.** `desktop:shutdown` runs
`DesktopShutdown` first, given the desktop's owner (`IDesktopBackend.WorkOwnerOf`: the daemon it
lives on, or null for the GUI's own layout, where the GUI still ends everything). Each record is
routed by its config's host identity (`DesktopShutdown.HostKey`, the same `ConnectionKey` the
transports use): a record on the owner's host is LEFT to the owner's `DesktopWorkStop`; the GUI
stops records on other hosts, its own raw PTYs, and a live binding to a legacy URI-keyed manager
on the owner's host — the one thing the daemon cannot attribute to a record — through `sm.stop
{legacyOnly: true}`, which refuses (and so stops nothing) for any manager that is not one. It then
calls `desktop.shutdown` with `expected`, `stopped` (ONLY what it actually ended — no longer every
id) and `onOwnerHost` (what it routed to the owner): a remote daemon cannot tell its own URI from
another host's of the same kind, so a record the GUI says is its own and that is not live there is
gone, not unplaceable. A failure throws before the daemon is asked, so the desktop is kept, and
`force` still forgets without stopping. Bound session-manager ids are retired only after the owner
has answered (`DesktopStopOutcome.RetireAsync`). PowerShell managers are still addressed by the persisted process key through `sm.stop`,
never created through `sm.connect`, and a stopped manager remains indexed if transcript deletion is
rejected, so the caller can retry. Bridge acquisition can still start a missing daemon under the
transport's existing bootstrap policy.

**A shutdown's question is made of fresh facts, and forgetting names its records.** The window asks
`desktop:shutdownPreview` first (`DesktopWorkFacts`, read from the desktop's owner), never its own
listing, and sends back what it showed (`seen`), so a desktop that gained work is kept. A host that
cannot be reached is named in the question that offers "Forget it anyway": at once when the connection
state already says it is down, else after the connect failed. That answer is `forget: [recordId]` →
`abandoned` on `desktop.shutdown`: only those records may be left, and everything else is still ended.
`force` stops nothing, which is why the window no longer sends it: one dead host used to leave the
desktop's reachable terminals running with nothing pointing at them. The words and the sequence are
`utils/desktop-shutdown.ts` for every place that offers it; a group is cleared out with one question
and never forgets anything.

**A record is this host's only when `OwnHostProof` proves it**: an instance id of this data directory's
daemons (`daemon-instances.json`), a transcript kept here under the record's key, or this host's own
interface address with this user on ssh's port. A host NAME never proves it, and a wrong yes forgets
another host's work. A desktop closed before a daemon replacement used to be refused forever. What is
left unproven, or is on another host, the daemon hands to an open window when a CLI or agent asked
(`ShutdownThroughWindowAsync`): the window stops it there and asks the daemon for the same shutdown. A
window's own request is never handed back, and nothing is forgotten on a CLI's behalf.

**A host's listing follows its daemon** (`hostDesktopsStore.applyChange`, from `desktop-sync`), and this
window's own shutdown, close and rename apply to it at once (`stores/desktop-edits.ts`). A desktop that
was shut down stays gone for the life of the page (`isGone`): a listing asked for before the shutdown can
answer after it. A new copy of a host's desktops subscribes there.

**A manager stop ends what its caller names, never what it does not** (`SessionManagerStopRule`, the
one owner — `sm.stop` and `sm.disconnect` both ask it). One manager can hold terminals several
desktops and windows show (a tmux pane runs in its leader's session, a docked or moved terminal in
the one it was born in), and only the daemon sees them all. Callers send facts in `processIds`: the
daemon process ids they show, plus the manager's session key or id when its shell is theirs (a
PowerShell tab's own id; a PTY tile's id when the session is keyed on it —
`DesktopStopNames.OwnsItsShell`). The page sends `sm:disconnect` only the FACTS of what it is
ending (`ending: {desktopId, processId, type, sessionKey, daemonProcessId, shownDaemonProcessIds}`, `endingOf` in
`desktop-shared.ts`); `SmHandler.NamedForEnding` reads the desktop's layout record (its row wins
over the page's facts, its attachment rows name the inline terminals) and asks
`DesktopStopNames.NamedForProcess` — the same rule the daemon's shutdown uses — adding the terminals the page holds live (a row lags its spawn). The page's own copy
(`namedForEnd`) is gone. The shell is kept unless named, so are live processes and in-flight
spawns not named; the reply then says `retained` (with `shellKept` / `keptProcessIds`), and a store
reading `sm:disconnected` as "gone" must skip `retained`. A named shell with unnamed live processes
left is marked `ReleaseWhenIdle` for the sweep; a reattach or adoption clears the mark. Transcripts
go only for what was named. No client decides "last user" — the page cannot see detached desktops or
other windows — and only the test reset (`closeAllSessions`) sends `allProcesses`.
