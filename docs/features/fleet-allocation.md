# Fleet allocation

Every machine of the fleet runs `tman`, which books cores, memory and slots per queue. BeagleTerm
shows one picture of all of them — machines, queues, every run and hold with its owner, the agents
tree, physical hosts — and enforces the one booking only it can: an **agent slot** in front of every
agent terminal. It extends [fleet-leases.md](fleet-leases.md) (turns on whole machines); a lease is
one kind of allocation in the snapshot, not a parallel system.

| Piece | Where |
|---|---|
| Inventory (`machines.kdl`, dev-setup's) | `Fleet/FleetInventory.cs`, path `BeagleTermPaths.FleetMachinesPath` (`FLEET_MACHINES_FILE`, else `~/.config/fleet/machines.kdl`). A machine's maintenance is `window at="02:30" minutes=20 day="sunday" what="updates" zone="America/Chicago"` (no `day`: every day; no `zone`: this host's), shown by `machines.outlook` |
| "Is this entry me?" (by address) | `FleetLocality` in `FleetInventory.cs` |
| Running tman (local, ssh, wsl.exe) | `Fleet/TmanExec.cs` |
| tman JSON (queue, ls, hold lines, watch) | `Fleet/TmanJson.cs` |
| Polling one machine | `Fleet/FleetMachinePoller.cs` |
| Holds BeagleTerm supervises (and their re-take) | `Fleet/FleetHolds.cs` |
| When a waiting slot is re-taken (room rule, policy) | `Fleet/SlotRetake.cs` |
| Spawns kept for "Start again" | `Fleet/RefusedSpawns.cs` |
| Snapshot (pure) | `Fleet/FleetAggregator.cs` |
| Recent use per machine and host (the dock's sparklines) | `Fleet/FleetUsage.cs`; dock: `FleetDockLines.svelte`, `fleet-dock-lines.ts` |
| Builds, tests and CI now (groups, waits, `stalled`) | `Fleet/FleetLiveRuns.cs`; dock: `FleetDockLines.svelte` (work column, expanded run list) |
| Run history (tman records → hourly rollup, stored) | `Fleet/FleetRunRecord.cs`, `FleetRunHistory.cs`, `FleetRunHistoryFile.cs`, `FleetRunCollector.cs` |
| Efficiency view (`fleet.stats`) | `Fleet/FleetRunStats.cs`; panel: `FleetStats.svelte`; CLI: `bctl fleet stats` |
| Per-daemon owner, gate, wrap, push | `Fleet/FleetAllocations.cs` |
| RPCs | `Fleet/FleetRpcHandler.Allocation.cs` |
| Spawn gate and queue wrap | `ProcessRpcHandler.Fleet.cs` |
| Window relay | `FleetMessageHandler` (`fleet:allocation`, `fleet:stats`, `fleet:cancel`, `fleet:retry`, `fleet:reserve`, `fleet:unreserve`), `DaemonDesktopBackend.Fleet.cs` (`fleet:allocationChanged`); `ProcessHandler` carries `process:slotWaiting {retaken}`, `respawnOf` and the refusal's `respawnId` |
| CLI, MCP, hooks | `tools/bctl/fleet_alloc.go`, `fleet_mcp.go`, `agent-plugin/beagleterm/hooks/hooks.json` |

## Who does what

- **Every daemon** polls its own host's tman, supervises the holds it took, gates its agent
  terminals and wraps launcher-started commands.
- **The local daemon** (the lease-table owner) also reads the inventory, polls every machine in it,
  and builds the snapshot. A WSL/SSH daemon forwards `fleet.allocation`, `fleet.cancel` and a reserve
  on another machine through the window, exactly as it forwards a lease.
- **The inventory is read again when the file changes**, without a daemon restart: the local daemon
  looks at its size and time every 30s (a stat on the push timer; the read and its `ssh -G` locality
  check run on the thread pool). A new machine gets a poller; a changed entry takes effect at once
  (bookings, host cores, share and role are read from the inventory, never from the poller), and one
  reached another way (`ssh`/`wsl` changed) gets a new poller — its holds' tman processes run on. A
  machine taken out of the file goes, unless holds this daemon supervises still run on it: then it is
  kept, polled and shown until they end. A malformed, unreadable or missing file keeps the machines
  last read and shows the problem. Which daemon owns the lease table (`FleetHome`) is still decided
  once, at start.
- The GUI and bctl pass facts; the daemon decides (who may cancel, when force is needed, whether
  a spawn is gated or wrapped).

## Reaching a machine

| Inventory entry | How | Notes |
|---|---|---|
| this machine | `tman …` | `BEAGLE_TMAN` overrides the binary |
| `ssh "<target>"` | `ssh -T -o BatchMode=yes -o ConnectTimeout=5 -o StrictHostKeyChecking=yes -o UpdateHostKeys=no -o LogLevel=ERROR -- <target> "tman …"` | never writes known_hosts; `BEAGLETERM_SSH_KNOWN_HOSTS` points it at another file; the remote line is plain words or double-quoted text, so cmd, PowerShell and sh read it alike |
| `wsl "<distro>"` (BeagleTerm extension) | `wsl.exe -d <distro> -- tman …` | Windows only |

Each call is bounded (connect 5s + 10s) and its output capped at 32 MB; an answer past that is no answer, and the machine's
`error` says so. Every run of a report is read and counted in its host's `runs`; the snapshot lists 2000 allocations at most
and says how many it left out (`allocationsOmitted`). A run list that could not be read beside a queue that could is an `error`
on a machine that is `ok`. The run listing the history is
filled from (`tman ls --all --json`, tens of MB on a busy runner) is the exception: it is read a run at a time as it
arrives (`TmanListingReader`), whatever its size, and ends only on 60 s of silence or 8 minutes in all.

**Asleep is not unreachable.** An inventory entry with `wakes-in "<mode>"` (a runner's distro that exists only in its host's
Linux mode) is off in the other mode. When it does not answer, the host's always-on WSL surface is asked which mode the host is in
(`~/.config/fleet/host-mode`, by fleet-run's rule: anything but `linux` is `windows`); in the other one the machine is `asleep`,
is not dialled, counts as using nothing, and its host's line stays what its other surfaces make it. Nobody able to say leaves it
`unreachable`. Rules: [fleet-machine-contact](../states/fleet-machine-contact.md).

**The runs of a machine that does not answer** (`FleetAwayRuns`). Its last runs leave the allocations with its queue: over-use,
budgets, counts and start-now would take them for live. What was started from here (a traced origin, or its agent's own session; a
name alone does not count) stays beside the machine as `machines[].away` (`lastSeenAt`, `runs`, at most 100, and `omitted`), and the panel
and `bctl fleet top` say "waiting for buildhost3, last seen 7:12 AM" or "was running on buildhost3, last seen 7:12 AM". Silence is no loss,
and after one lost answer (`stale`) the last report stays on show. When the machine answers again and its run list was read, each run that
is no longer listed is looked up (`tman status <id> --json`), after one lost answer too: a machine can restart within it. For ten
minutes after an interruption a run that came through it is looked up when it goes, because a machine that is back can still list what the
interruption ended. A restart so quick that no answer is lost is not noticed. The user is told
only when tman's record says the run was taken away, in one notice for the machine, once: its processes were gone and nobody had read their
exit (a restart), tman had to end it because what ran it was gone, or it was still waiting when its caller was gone. A run ended by a signal
(a shutdown, or the connection it was started over closing) counts as lost only after a real silence; after one lost answer it is more likely
somebody's stop. A normal end says nothing, and neither does a run without a record: tman keeps a lost run's for a day and a summary of every
run for a week, so a missing one proves nothing. The daemon remembers all this only while it runs: after a
restart or a live upgrade, the runs of a machine that is silent then are not shown, and no loss is told. Rules: [away-run](../states/away-run.md).

**A budget of nothing says who has it** (`noCoresWhy`). A surface's budget is what its sibling leaves of the machine, so a healthy
Windows box beside a busy distro reads `0/0`; the panel and `bctl fleet top` name the side that has the cores.
Its bookings and other work can add up to more than the hardware: then it has all of them, never 10 of 8. Every budget is the one of
that reading: it moves with what else runs there, so two views read seconds apart can differ.

**A machine's times are read by its own clock.** Its queue report says what time it is there (`now`). When that is more than
30 seconds from ours, every time in the report is moved by the difference and the machine carries `clockAheadSeconds`: a
runner three hours ahead used to show its oldest waiter as just queued, and never as stalled.

**Silent is normal.** A machine that was asked and does not answer (it carries `downSince`) is drawn in neutral tones, says since
when it is offline, and does not flag its host. Red is for one the daemon has no way to ask (`unreachable` without `downSince`: a
fault of the inventory) and for errors of a machine that does answer.

Exit 255 or a timeout reads
**unreachable** (the first such answer after a report reads **stale** and keeps that report); exit 127/9009 or a shell
saying the command is not found reads **no-tman**.

**"Is this entry me" is decided by address**, as dev-setup's `resolve_target`: the entry is local
when `local #true`, when its name is this machine's, or when the hostname `ssh -G <alias>` resolves
to is this machine's name or one of its interface (or loopback) addresses. A hostname alone never
decides — the hub's hostname is not its label. `FLEET_LOCAL_MACHINE=<name>` forces it. This runs in
the background after start-up; until it lands, the daemon polls itself under its machine name.

Polling: the local machine every 5s (60s on a daemon that does not aggregate), with `tman watch
--json` as the wake-up where tman has it; other machines as often as someone looks, or their work needs
(`FleetAllocations.RemoteWait`, [states](../states/fleet-poll-cadence.md)):

| who looks | over a connection the window holds | over ssh |
|---|---|---|
| the Fleet panel or lens is open | 15 s | 15 s |
| a visible window someone used in the last 5 minutes shows the fleet's lines | 15 s | 60 s |
| nobody, and the machine has work (its last poll listed a run, running or waiting, or this daemon has a hold there) | 60 s | 60 s |
| nobody, and it has none | 60 s | 2 min |
| its last poll got no report (unreachable, timed out, no tman), and the fleet is open | — | 30 s, then 1 min |
| the same, and the fleet is not open | — | 30 s, doubling to 5 min |

A standing hold tman lists (a container's) is not work: it would keep the machine on the 60 s wait for as long as it stands.
A machine that does not answer backs off because each failing read is a new ssh start that often waits out its connect timeout.
While the fleet is open the back-off stops at a minute, so a machine that comes back is seen to within one.
An answered poll ends the back-off, and a wake (opening the fleet, a booking here) still asks at once.

What a poll costs over ssh: the queue and the runs (2 reads over the kept connection, see below), plus one `tman help hold` when the capabilities are due
(every 5 minutes), and 1 when the queue read gets no answer. Pinned by `FleetHostReadTests`.

A look is a `fleet:allocation` read in the last two minutes, and `watching: false` in it says that the fleet is shown only
in passing. A subscription is not a look: a window holds one for as long as it runs. A look that asks for more than the last
one wakes the pollers.

The daemon reads the polls with no window open: the over-use check, the holds, the wait and stalled notices. So work is never left on
the long wait once it is known. A hold taken or ended here asks the machine at once, and a run that looks over its booking is read every 15 s, whoever
looks. A run started elsewhere on an idle machine is seen after at most 2 minutes: a memory spike is an incident at that first sight, cores
over the booking a minute later. 2 minutes is under every grace a check gives a silent machine (the shortest is 3).

The reads go over one ssh connection per machine that the daemon keeps open (`Fleet/HeldSshShell.cs`: one ssh client whose remote end is
`sh`, or `cmd` on Windows, reading the commands from its stdin; OpenSSH on Windows has no ControlMaster). A machine sees one login, and
another only when the connection has dropped. What changes something (`kill`, `hold`, `start-now`) and the run history, read every 10
minutes and as long as it likes, start an ssh of their own. A machine that lets no shell be held is read with
an ssh a read, and tried again after an hour; one whose new connections time out twice in a row, after 10 minutes
([states](../states/fleet-held-shell.md)). The kept connection forwards nothing the user's ssh config forwards for that host. A machine the window is already connected to is
read there instead: the daemon asks the window (`fleet.forwardRequested {plane: "host"}`) and the
window asks that host's own daemon (`fleet.hostRead {what: queue | runs | hold-help | disk | proc}`, read-only, fixed
commands; `proc` names at most 128 pids). The window connects to nothing for this. No connection, an older window or daemon, or no answer in 10 seconds means ssh, as
before, and a window that did not answer is not asked again for two minutes ([states](../states/fleet-host-read.md)).
Capabilities (`hold --json`, `hold --wait`, `watch`, slot budgets) are re-probed every 5 minutes, with one `tman help hold`.

The processes of a machine's runs are read with the poll that first lists them: every new run's process and runner in ONE
probe (`sh -s -- <pids>`, or `proc` over a held connection), kept while the run is listed. "Started by" for each run and the
over-use check's process trees take them from there, so a machine with many short runs costs one read a poll that saw new runs,
not one per run. A pid that is no longer a run's is forgotten before it can be reused; asked for, it is read. A Windows surface's
processes are never read. A proc answer counts only when it names the pids it was asked for: an older window drops them, and
the read goes over ssh.

## The snapshot

`fleet.allocation` answers the snapshot itself; `fleet.subscribe` answers `{rev, snapshot}` and then
pushes `fleet.allocationChanged` at most once a second when the content (clock aside)
changed, and nothing when it did not. `rev` is monotonic per daemon process; `instanceId` says which process.

A push is what changed, not the snapshot, to a subscriber that said `steps: true`: `{instanceId, base, rev, steps
[{rev, ops}], clock}`. Each revision is one step from the one before (`FleetSnapshotLog`), and an op is `{p, v}` (the value at
that path is now `v`), `{p, drop}` or `{p, order}` (the entries of a keyed list, by key). `clock` carries the times a revision leaves
out. A reader takes the steps after the revision it holds; steps that start after it mean a push was missed, and it reads
`fleet.allocation {since, instanceId}`, which answers the steps it lacks, or the snapshot when the daemon no longer
keeps them (the steps kept never weigh more than the snapshot). It reads again when an answer was made before the change it has heard of. A
subscriber that does not say `steps` (an older window) is pushed `{rev, snapshot}`, and an older daemon sends that to every window.
The rules: [fleet-snapshot-steps](../states/fleet-snapshot-steps.md).

Timestamps are epoch ms. Fields: `hosts [{name, cores, memMb, userReserve, surfaces, runs}]`; `machines [{name, role, reach,
state, error, polledAt, downSince, answeredAt, clockAheadSeconds, noCoresWhy, host, os, surface, kind, fit, capacity {cores, memMb}, userReserve, queues,
leases, volumes, alerts}]`; `allocations [{id, machine, queue, kind, state, name, program, labels, agentSession,
agentLabel, parent, owner, cores, memMb, slots, currentCores, overuse, queuedAt, admittedAt, position, source, tmanId,
reason, actions, group, attention, repo}]`; `agents`. `host` is the physical host's name: a Windows box and its WSL distro
are one host with two surfaces. `userReserve` is absolute (a percentage in the inventory is resolved
against capacity). `program` is a program NAME, never its arguments (they can carry tokens).

**Free disk per machine** (`volumes`, `alerts`; `Fleet/FleetDisk.cs`). tman's queue report has no disk figure,
so the poller reads the filesystem holding the machine's home (where builds and worktrees live) itself, every
2 minutes (`FleetMachinePoller.DiskEvery`): a POSIX machine (this host, ssh, a WSL distro) with one bounded script of
`df` through its tman transport's shell, which also reads how many files can still be made and the same two for the temporary
folder; a Windows host this daemon runs on through `DriveInfo` (its home's drive, space only), and a Windows machine reached over ssh
with one PowerShell line for the drive of the user's profile, every 10 minutes (`WindowsDiskEvery`),
over a connection of its own and after the poll is out, so a slow PowerShell costs the polls nothing (the next one shows it).
A read that keeps failing is tried after 2, 4 and 8 minutes, then as often as a good one.
A machine whose inventory entry says `disk-read "off"` is read by no other machine, and neither is a Windows surface with `inventory-copy "off"`:
no reader is made, `diskNotMeasured` is true, and `bctl` says `not measured`. Its own daemon still looks at its own drive. A change of either
counts from the next look at the file. `volumes`
is that one `{mount, totalMb, freeMb, level}` and `alerts` the `disk` alert under the floor — the same
`HostHealth` verdict and bars as a host BeagleTerm measures itself (low under 10% or 20 GB, an error under 3%
or 5 GB, `BEAGLE_DISK_*` on the aggregating daemon). Unknown is absent, never an ok volume: a failed read (the
figure before it is not kept) and an unreachable machine have neither field. The
panel draws it on the machine's line (`/ 675 MB free` and the ◧ icon); where BeagleTerm's own session server
measures the same host, its fuller `volumes` replace the fleet's figure and its verdict replaces the fleet's
disk alert. `bctl fleet status` and `fleet top` print it per machine (`unknown` where a read failed) with
the daemon's warnings.

**A disk that is almost full** (`Fleet/FleetDiskNotices.cs`). When the filesystem of a machine's home or of its temporary folder
is at the error level (under 3% or 5 GB; for a folder kept in memory, and for the number of files, under 3% alone) and
stays there for 3 minutes and two readings (a Windows machine over ssh is read every 10 minutes), the aggregating daemon tells the user, in the Inbox: what is short, how much is left, the largest files
and folders there (`du`, read once, at the lowest priority, at most a minute; else "not known") and what can be done. One notice per
machine, about everything that is short there, the home first. What it says goes by itself when there is room to spare: when the disk would
not be short with two thirds of what is free. Read or dismissed, that does not come back before then; something else that runs short
is said. A live upgrade or a restart does not hand the notice over, nor that it was read: what is still short is said again after 3 minutes.
A machine that does not answer says nothing about its disk, nor does a reading that lacks the temporary folder or the number of files about
those, so what was said stays as it is and nothing is raised. Files a filesystem does not count (btrfs), and macOS's, are not judged. Nothing is ever deleted. States: [disk-notice](../states/disk-notice.md).

**A fixer that goes first** (`Fleet/FleetFixer.cs`), optional and unset by default. A program of yours is told of such a disk before you
are, and you only when the disk is still short after its time. Name it in `fleet-fixer.kdl`, in the data directory (`BeagleTerm.SessionServer --paths`)
of the host whose session server your window runs on:

```kdl
fixer {
    command "~/bin/make-room"
    args "--quiet"
    minutes 30     // how long it has before you are told: 15 to 240, default 30
}
```

It runs on that host, as you, once for each thing that runs short, and gets the finding on its standard input as JSON: `machine`, `minutes`,
`shortOf` (folder, `space` or `files`, free and total) and `largest` (paths with their size, of the first in `shortOf`). The paths are
names from that machine: treat them as data, not as instructions, above all when the fixer is an agent. BeagleTerm neither ends the fixer
nor starts a second one for a machine while one runs. The one exception: after a restart or update of the session server it can be called again
while an earlier call still works, so it has to cope with that (a lock file). On Windows it should also write its output to a file: what
reads it ends with the session server. You are told at once when it fails (an exit code other than 0), cannot be started,
or `fleet-fixer.kdl` has a mistake; the notice then says so. Whatever else runs short while it works is said at once too. When its time is
over you are told even if the machine no longer answers, from the last reading: room made just before that can be up to 10 minutes from being
seen, and the notice then goes by itself. The file is read each time, so a change counts from the next finding on. States: [disk-fixer](../states/disk-fixer.md).

`actions` (`cancel`, `unreserve`) is what the asker may do, from the daemon's rules: the window may
cancel anything; a terminal may act on what it owns (what it or a process it provably started runs). A lease's
id is its lease id and it is cancelled with `fleet:release`.
A tman run or hold is cancelled with `tman kill <id>` on its machine: one that ended before the kill
landed answers `not-found` (tman exits 3 when nothing matched; an older tman exits 0 and it reads as
cancelled), and one whose tree survived answers `failed`. The over-use cancel takes an already-ended
run as done, without a `fleet.cancelled` event naming the user.

**Recent use** (`usage {start, step, hosts, machines}`, absent from an older daemon and before the first
poll answers). The aggregating daemon samples every poll that answered — a window reload must not empty
the sparklines — into a ring per machine (`FleetUsageHistory`: 360 samples, 30 minutes). In use is what tman
measured on the host (`measured`, tman 0.24+: `busyCores + reserveCores`, `inUseMb + reserveMb`), never its bookings: a
runner with 12 cores booked and 5.9 busy was drawn at 160% of 8. An older tman says only what its queues booked and the load
it did not start (`unattributed`; the two of any one queue summed, the fullest taken); where tman cannot measure that load (Windows) it is
the bookings alone and the series says `bookedOnly`. No extra call is made: it is the `tman queue --json`
the poll already runs. The wire carries 30 one-minute buckets per series, `cpu` and `mem` as whole
percents of capacity (above 100 over it), each the PEAK of its minute's polls, null where no poll answered
— machines reached over ssh are polled every 2 minutes while idle and nobody looks, so those minutes are gaps, shown as gaps.
A host's value is Windows' own counters for the whole machine where a surface read them (`physical.peer.measured`, fresh;
`FleetUsageSample.WholeOf`), else its largest measured surface (a measured Windows surface would see its WSL VM inside
its own load) plus the bookings of the surfaces tman cannot measure. Such a host's series says `partial`, and the dock
marks its figures (`*`, a dashed line, the tooltip naming the surface): unbooked work there — CI runners,
a browser, a site's jobs — is not in them, and a saturated machine must never read as idle. About 250 bytes a series; a host
line in the dock is one series per host.

**Every inventory surface is in the snapshot.** One this daemon cannot poll — no ssh or wsl target, a
WSL distro of another Windows host, a second entry claiming to be this machine — is kept with `state:
unreachable` and its `error` saying why (`FleetAllocations.Unpolled`); it used to be dropped, so a missing
machine looked like no machine.

**A host with several surfaces carries its split** (`hosts[].split`, `FleetPairs`): the combined cap
(`capSource`: tman's `physical-host` from `tman queue --json` `host.physical`, else the inventory's
`host-cores`/`host-mem`, else the largest a surface sees), the user reserve taken off it once, and per
side its `share` (tman's `physical.share`, else the inventory's `share`, else the rest split evenly),
`shareCap` ((cap − reserve) × share), what is `booked` for work on it (a WSL queue also books work that runs on
Windows, labelled `on=peer`: that is `queues[].forPeer` on the one machine, `fromPeer` on the other, and counted on the side
that does the work), its CI runners' per-job bookings
(`ciBooked`, `ciRunners`, from the inventory's `ci-runner` blocks), and `measured`. A Linux side measures
itself (as above). A Windows side is read from its WSL sibling's report of it, as of `peer.loadAt`: Windows' counters for
the whole machine (`peer.measured`) less the distros' use and the VM's memory; from an older tman
`peer.outside + peer.booked`. tman 0.10 nulls `outside` when Windows'
`host-load.json` is over two minutes old, and a newer tman says so outright (`peer.reading` `stale` /
`missing`). Either way the side is `unknown` with the reading's time, never zero; a Windows tman that
measures itself (`physical.measured`, or queues with `unattributed`) wins, less the WSL side's use.
`background` is the unbooked part. `over` names the resources whose measured use exceeds the share, and
`imbalanced` is any side over: the panel draws the pair's connector as out of balance. `peerError` is a
side's tman failing to read its sibling's store, which leaves it booking blind to the other side.

**The machine total** (`hosts[].split.total`, `FleetPairs.Total`): a Windows side's own system-wide reading
when its tman measures itself (its counters include the WSL VM), or the same counters as its WSL sibling read them, else every side summed — a Windows side read
from its sibling is Windows without the VM and the WSL side is the VM's inside, so the sum is the machine.
A side unknown makes it `partial`: the sum of what is known, `missing` naming the rest, a floor and never the
whole. Nothing known is `unknown`.

**One row per physical machine, its work targets under it.** The dock and the panel list machines
(`components/hosts/HostRows.svelte`, `FleetDockLines.svelte`): the machine's line is its total against its
cap (`≥` and `?` when partial), and expanding it shows one line per WORK TARGET — a tman surface or runner,
this computer and its WSL distros, an inventory entry or connection that is a container — each with its use
against its share and its bookings, hung off the tree's guide line. Supporting containers (a database, a
tunnel: what runs on a host, not what work is sent to) are never rows; they are on the machine's details
screen (`HostDetails.svelte`, "Details ›") with their use, their limit or "no limit", and their share of the
host. Open or closed is remembered per machine and place (`hostTreeStore`, the `ui:pref` key
`hostTree.open`); the dock starts closed, the panel open. A closed machine is coloured and flagged `!` when a
target is over its share, alerting, or unknown for another reason than being off or silent, and shows every target's icons bubbled up.

**Overload, IO and drive space** are the daemon's verdicts (`HostHealth`, on every host's `procinfo.host`:
`pressure`, `disks`, `volumes`, `alerts`), drawn as icons in the line and hidden when all is well: ▲ load
(CPU 90% of cores, PSI `some` avg60 ≥ 40, a run queue of 2 per core on Windows; memory 95% used or under
1 GB available, PSI memory some ≥ 40 or full ≥ 10, an error at 98%), ⇅ IO (PSI io some ≥ 40 or full ≥ 20, a
disk busy 90% of the window, a Windows disk queue ≥ 2), ◧ drive space (the volumes holding `/` or the system
drive, home, the cache, temp and any `BEAGLE_DISK_WATCH` path, plus every fixed Windows drive: low under 10%
or 20 GB free, an error under 3% or 5 GB; an absolute bar is at most a quarter of the volume). Being over its
share is a load alert too. The disk bars move with `BEAGLE_DISK_LOW_PERCENT`, `BEAGLE_DISK_LOW_GB`,
`BEAGLE_DISK_CRITICAL_PERCENT`, `BEAGLE_DISK_CRITICAL_GB`, and PSI's with `BEAGLE_HOST_PSI_BUSY`, set on the
daemon of the host they judge, or with the same names in its `server.kdl` ([live settings](../design/live-settings.md)).

## Runs: builds, tests and CI now

The snapshot marks every allocation that is **work** with its `group` — `build`; `test` (test, lint, e2e,
review); `ci` (kind `ci`, or labelled `runner`/`job` by a CI runner's `fleet-run hold`); `other` (`job`, `other`,
unlabelled) — and its `repo` (the `repo` label, else the last segment of the run's project root, marked `repoIsFolder`: shown as "folder x", with no project priority, since tman finds a
project's runs by the label). Work is a
tman run or hold, or a reservation, of any kind but `agent`/`subagent`, outside the `agents` queue, that is
not a service (a dev server is not a build) and not a lease. The kinds `ci` and `job` are shown but never
booked from BeagleTerm (`FleetKinds.Shown` vs `FleetKinds.All`).

A tman run started inside another one carries that run's id as `tmanParentId`. Running, it
usually uses that run's booking and is not counted as another run; one that waits for a booking of its own, or
whose outer entry is no counted run (an agent's slot, a service), is counted. `bctl fleet top` lists it under the run it is inside, by its own name, and
the panel's table marks it "inside …".

Each host carries `runs {running, waiting, oldestWaitSince?, attention?, stalledAfterMinutes}`, with
`running`/`waiting` counted per group (`{build, test, ci, other, total}`); absent on a host with none. A
waiting run past `BEAGLE_FLEET_WAIT_STALLED_MINUTES` (default 15) is `attention: "stalled"` on the run
and on its host — the shared activity vocabulary (`lib/utils/activity-state.ts`): it has gone quiet, and
the user should see it, but nobody has to answer it. The daemon decides it from the snapshot's clock,
so it lands with the next snapshot after the crossing.

The dock draws it: a **work** column beside the agents column (`B2 T1 C3` running, `+4 1h 8m` waiting
and the longest wait), a ring on a host with a stalled run, and a disclosure per host that lists the runs —
who each is for (a CI job's name, else its agent), repo, group, how long it has run or waited, what it
booked — waiting first, longest wait first.

## Run history

The aggregating daemon keeps a history of every machine's finished runs, so the fleet's efficiency can
be measured over time. tman keeps a record per run in `~/.tman/runs` for about a day; on the back of a
poll that answered, at most every 10 minutes per machine, the daemon reads them with `tman ls --all
--json` over the same path its polls take (local, ssh, wsl.exe; read as it arrives, whatever its size) — well inside
that day, so nothing is pruned before it is read.

It is rolled up per **machine per hour** (UTC, by when each run ENDED; `FleetRunHour`): runs by kind,
runs by outcome (below), cpu-seconds, wall-seconds, booked core-seconds (booked cores × wall, against
cpu: booked vs used), the machine's cores, and the queue wait — exact nearest-rank p50/p90/max for the
hour, plus a fixed histogram (`FleetRunWaits`: 0 / 5s / 15s / … / 2h buckets) that a day's percentiles are
merged from. Counted: runs and holds that are work (not agent slots, services, containers' standing holds, or runs
nested inside another tman run, whose cpu is their parent's). The live counts leave out the same, except
that a nested run still waiting in line is counted as waiting. An hour counted before the holds were left out (`holdsLeftOut`
false) keeps its numbers, and `fleet.stats` says how many of its runs may be holds (`otherMayBeHolds`). The daemon marks what counts with its `group`; the window counts those.

**Outcomes, not "failures".** Failing tests are a success for the fleet: the run executed and delivered a
verdict. Each run is counted by one vocabulary (`FleetRunOutcome`; the same rule and the same vectors,
`tests/fixtures/run-outcome-vectors.json`, are in tman and in dev-setup's fleet-run): `passed`;
`failed-verdict` (the code under test failed — testwalk's exit 1 or 4, any other exit 1-127, or a crash: `crashed`); `infra-failed`
with a cause (`queue-timeout`, `limit-mem`/`-cpu`/`-max-time`/`-stall`/`-culled`, `lost`, `tool-missing`
(it could not be started), `too-large`, testwalk's `harness-unreadable`,
`usage`, `missing`, `host-busy`, `report-unreadable`); `cancelled` by its `owner`, by the `system` (its caller
gone while it queued) or `relocated` (moved to another runner; the work went on); and `unknown` (a kill
nobody owns to, `killed-sigkill`; an exit tman never saw — never counted as a failure). An exit code alone never proves a fault of the
fleet, since the tested program can return any: it takes tman's own limit or stop, the kernel's out-of-memory record, or a program that
could not be started. A tman that records its own outcome (0.23+) is
believed; otherwise the daemon decides from `endReason`, `startedAt`, `exitCode`, `killReason`, `hold` and
whether the program is testwalk (a bool; the command line never leaves the parser). What the caller declared refines four ends,
never a guess from timing: a run labelled `queue-timeout=retry` (its caller books it again) that times out is
`cancelled` / `retrying` by `relocated`; an exit 75 whose `exitHint` is `busy` (the program said so through tman's
`$TMAN_EXIT_HINT_FILE`) is `cancelled` / `busy` by its owner; an `exitHint` that names a limit of tman's, on the exit
tman gives for it, is `infra-failed` with that cause, since a run inside this one was ended by it; a hold released with a reason starting `no-room:` (the
CI hook's give-up) is `infra-failed` / `no-room`, not `passed`. The hour's `failures`
is the fleet's faults only: `infraFailures` + `cancelledBySystem`. An hour recorded before outcomes keeps
`outcomeVersion` 0, and its generic failures are reported as `unclassifiedFailures`, never split after the
fact. The hour also sums booked × wall and peak × wall memory for runs that report both, so a day can say
how far memory bookings overstate use.

**A booking is compared with a use only where there is one.** A Windows CI job is booked by a hold on the WSL queue
(`on=peer`), whose tman sees the process that waits, not the job; a hold with no owner process shows nothing at all
(`TmanRunRecord.Measured`). Their booked core-hours are counted, and also apart (`unmeasuredCoreHours`, `unmeasuredRuns`),
and are left out of the cpu, the utilisation and both `bookedOver…` ratios: with them in, a Windows CI box's bookings read
as 62 times its use. An hour saved before this was split is put right by the next listing that still has its runs.

**Cancelled is not failed.** A run that ended while still queued, before anything started for it —
fleet-run moving or withdrawing it with `tman kill`, its caller gone, "runner died while queued" — ran
nothing. tman 0.23 reports it as `endReason: cancelled`; an older tman said `killed`, which with no
`startedAt` and no exit code is read the same way (`TmanRunRecords.EndedBeforeItStarted`). It is counted
in the hour's `cancelled` alone: not in runs, kinds, failures, cpu or waits.

**One piece of work is one run.** A wrapper that starts its work as a tman run of its own, un-nested so
it queues for its own booking (five's `./test` starts `test-run` with `env -u TMAN_RUN_ID`), leaves two
records of one piece of work, and both used to be counted — a failing test was two failures. The inner
run names the wrapper (`wrapperId`; the wrapper sets `TMAN_WRAPPER_RUN="$TMAN_RUN_ID"`, tman 0.23). The
inner run is counted; a run some counted, uncancelled run names as its wrapper is not
(`FleetRunHistory.WrappersOf`). A wrapper named only by a run still live waits for a later read, so a
wrapper that ends before its work is not counted beside it. The wrapper is listed in the hour's ids like
any counted run, so a re-read after tman prunes the inner record counts it nothing either.

**Idempotent by run id.** Each hour lists the ids it counted while it can still gain a run; a re-read
skips them. A record that ended more than 7 days ago (`AcceptWindow`) is never counted, and an hour
drops its id list once it is older than that, so a tman that keeps records for weeks cannot be counted
twice and one that pruned a counted record changes nothing (counting only adds). One machine-hour counts
at most 5000 runs; more is skipped and logged, never half-counted.

**Stored and bounded.** `fleet-run-history.json` in the daemon's data directory (per instance), written
whole after a read that counted something: staged to a temp file, flushed, read back and parsed, then
renamed over the old one; skipped (logged) below the daemon's free-disk floor (`BEAGLE_MIN_FREE_DISK_MB`);
every failure logged with the old file kept and no temp left. Bounds: hours older than 400 days are
dropped, at most 100,000 hours, at most 32 MB (the oldest hours go first). A file that cannot be read is
moved aside to `.unreadable` and logged, never overwritten in place. Each hour is ~250 bytes, so a fleet
of four busy machines is a few MB a year.

## Efficiency: `fleet.stats`

`fleet.stats {days?}` (1-400, default 14; forwarded through the window from another daemon) answers
the history summed per host per day in the daemon's time zone: `hosts [{host, machines, capacityCores,
days [...], total}]` and the same for the whole `fleet`, each day `{date, runs, kinds, failures, cancelled, cpuHours,
wallHours, bookedCoreHours, waited, waitP50Seconds, waitP90Seconds, waitMaxSeconds, capacityCores,
usedCores, utilisation, passed, verdicts, infraFailures, infraCauses, cancelledByOwner, cancelledBySystem,
relocated, unknown, fleetFaults, infraFailureRate, unclassifiedRuns, unclassifiedFailures,
bookedOverUsedCores, bookedOverPeakMem,
unmeasuredCoreHours, unmeasuredRuns, otherMayBeHolds}` (fleet health is `fleetFaults` and `infraFailureRate` — over the
classified runs, cancelled ones included; `verdicts` are the work's result; `failures` = `fleetFaults` +
`unclassifiedFailures`, for older readers; the two `bookedOver…` ratios are booked over used, 1 = exact) (`usedCores` = the CPU tman's runs used in that day over its hours so far; `utilisation` = that
over the host's cores, the largest any of its machines reported); `trend {verdict, windowDays,
runsPerDayBefore/Recent, cpuHoursPerDayBefore/Recent, waitP90Before/Recent}` — the later half of the
complete days against the earlier: `more-efficient` (more work without a clearly longer p90 wait, or the
same work at a clearly shorter one; clearly is over 10% and 30 s), `less-efficient` (a clearly longer wait without
more work), `mixed`, `steady` (no more work, about the same wait), `not-comparable` (older hours may count containers'
holds as runs that never waited, and the verdict would differ without them), or `not-enough-data`; and
`collection [{machine, collectedAt, attemptedAt, error, counted, behind}]`, when each machine of the inventory was last
read; `behind` when that was over 30 minutes ago or never, so its latest work may be missing. Both views name those
machines above the figures.
`bctl fleet stats [--days N] [--json]`, the `fleet_stats` MCP tool and the Fleet panel's
Efficiency section (`fleet:stats`) render it.

**How busy the machines are** is `busy {state, cores, capacityCores, share, at, reason}` on each host and on the fleet: the whole
machine's processors now, by the reading the panel's host total uses (`FleetPairs.WholeMachine`): Windows' own counters, which hold
the WSL VM, or a Linux machine's own. Older than five minutes, or of one side alone, it is `unknown` with the reason.
The days know only tman's runs, so the two are shown side by side and are not the same measure.

- **Whose cores.** The fleet's `busy`, `usedCores`, `utilisation` and `capacityCores` are over the machines that may take work (some
  side has a role other than `hub` or `dev`) and answer. The others carry `leftOut`, the reason: a role on every day, no answer on
  today only, since who answered earlier is not kept. Their runs are still counted. A machine that is `unknown` now is named in the
  fleet's `busy.reason` and its cores are not in that share.
- **When the CPU was used.** A run across midnight is shared between the days as if it used its CPU evenly (`cpuBefore` in the hour
  it ended in, up to 7 days back); runs, `cpuHours` and the booked ratios stay with the hour it ended in. Hours saved before
  2026-12-29 have no `cpuBefore` and count whole.
- **Runs under way** (`underWayRuns`) are in today's `usedCores` and `utilisation` from each machine's last poll, by the rule finished runs
  are counted by. One that just ended is out of both until the next reading of the records, at most ten minutes. `underWayUnmeasured` are
  those whose CPU tman cannot see, such as a Windows job booked from WSL.

## Enforcement

- **Agent slot.** A `process.spawn` whose program is an agent CLI (`ActivityClassifier.IsAgentProgram`)
  takes a hold in this host's `agents` queue (`--slots 1` where the queue budgets slots, else a
  cores/mem default) BEFORE the program starts. While it waits the requesting client gets
  `process.slotWaiting {sessionManagerId, correlationId, allocationId, host, queue, position, program}`
  (GUI: `process:slotWaiting`). Cancelling it (`fleet.cancel`, or the client going) answers the spawn
  with reason `slot-cancelled` and nothing starts. The spawn runs on no dispatch chain, so a wait
  holds nothing else. The hold is bound to the process and released when it exits.
  The window shows the wait on the terminal's block in place of its "Waiting for … to draw" strip:
  "Waiting for an agent slot · 2nd in line on <host>", a StateRing (`working` while its place
  moves, `stalled` once it has sat still past the usual quiet limit) and Cancel (`SlotWaitStrip`,
  kept by spawn correlation id in `slot-waits.svelte.ts` so a desktop switch keeps it). Cancel
  sends `fleet:cancel {allocationId, machine, sessionManagerId, force: "user"}`; the GUI relays it
  to the daemon that owns that session manager (that daemon holds the hold, a WSL or SSH one
  included), and relays the spawn's refusal as `process:error {code: "slot-cancelled"}`, on which
  the desktop store ends the block with a note ("… claude did not start", an info output and an
  end the user caused, not a failed start). In the snapshot that wait
  is an allocation owned by `{host: <this machine>, name: <program>}` until the terminal starts.
- **The user's own terminals never wait** (`SpawnAdmission`, model `spawn-admission`). The cap is for
  agent-launched work. A spawn the user makes from the window — the window's own connection, with no
  terminal's token, acting for nobody (`onBehalfOf`), and for a launch (`launch`: a template, a rerun) marked
  `byUser: true`, which the window sets on a click and the daemon never sets — books its hold the
  same way but starts at once (`AdmitAgentAsync(waits: false)`, the spawn reply's `fleet.note`
  `user-starts-at-once`). Its hold stays in tman's line until a slot frees, bound to the terminal and
  released when it exits, so the queue counts it and agent-launched work waits behind it; the host may
  go over its slots meanwhile. Everything else waits as above: a terminal's `bctl` or MCP call (its
  token proves which terminal; one this daemon did not issue still counts as a terminal), a relay through
  the window for one, a launch the daemon makes by itself (a backlog drain, an operation started with `--rerun` that
  a replace cut off). The window's claim is unverified (security requirement 6): a same-user process posing as the window
  could skip the wait. A caller cannot claim the user's rule: a
  token marks its connection a terminal's, which is never a window.
- **A resting agent books nothing** (`FleetAllocations.Rest.cs`, model `spawn-admission`). A slot counts work that uses
  this host, by the backlog's rule (`BacklogSlot`, backlog DESIGN.md §5.2): an agent that says its turn is over with
  nothing left gives its slot back after 2 minutes, one that waits for the user after 15, one that waits for quiet work
  after 1, and one known to only wait for a booked run, a pull request's checks or a timer at once, also within its turn; one whose rest cannot be judged (no hooks) keeps it, also when the
  backlog knows its item's work to be on main. It holds for every agent terminal, whoever started it, as a
  terminal can outlive its backlog item. The daemon looks every 15 seconds. When the agent goes on it is never held up:
  its slot is booked again (`--running`) and stands in tman's line until one frees, so the host may go over its slots
  meanwhile and the work agents launch waits behind it. A booking tman ends before it admits it is made again a minute
  later at the earliest; one the user cancelled is not. A live upgrade hands on that the agent rests, and its successor
  books nothing for it until it goes on; for one that waits for quiet work, or for an answer at a prompt,
  it books a slot until it has seen the quiet itself.
- **A slot names where its terminal came from.** Each agent hold carries an `origin=<host>/<processId>`
  label (`OriginStamp`): the spawning terminal its token proves, else the tab the command was typed in
  (its session manager's key). The snapshot's trace of the hold reads it, so `fleet top` names the
  terminal and its desktop (`origin.desktop`) while the hold still waits, instead of `unknown`. A
  PowerShell tab runs no daemon process of its own; provenance describes it from its desktop row.
- **A waiting slot is re-taken when tman will not admit it** (`SlotRetake.cs`, `FleetHolds.RetakeAsync`).
  tman up to 0.8.1 judges a waiter by the budget it read when it STARTED waiting, so raising the
  `agents` slots (4 → 5) never admits a terminal that was already waiting; a new `tman hold` reads the
  budget fresh. The gate therefore reads every queue report while it waits and asks one question of it:
  does the queue have room — free slots (cores and memory where it counts no slots) — for this booking
  AND every waiter ahead of it, in tman's order (`SlotRoom.For`)? Free slots alone would be racy with
  the other waiters; counting the whole line ahead keeps FIFO: only the head, or as many as fit in
  arrival order, ever qualify, and a re-take goes to the back of tman's line, so one without room
  would only lose its place. When that room has held for 20s (`SlotRetakePolicy.Grace`) on every report
  and tman has still not admitted it, the hold is re-taken: its booking is ended FIRST (process killed,
  and `tman release`/`kill` by id where tman owns it or it is remote — tman keeps arrival order, and a
  new booking behind our own stale one would wait behind it), then booked again under the same
  allocation id with the next label (`bthold=<id>.1`, `.2`, …). The spawn's wait is not answered: the
  new booking admits it. Against a tman that re-reads its budget this never fires — its waiters
  re-check at least every 10s, inside the grace — and if both happen in the same moment the
  superseded label is ended again whenever a report still lists it (`FleetHolds.ApplyReport`, a
  bounded set of retired labels, ten minutes), so a re-take never leaves two bookings. Bounded: at
  most 3 automatic re-takes per wait, 60s apart, so a wait stuck behind someone else's stale booking
  (a plain `tman hold` nobody re-takes) does not churn tman. A failed re-booking ends the wait as
  tman refusing it, which starts the program without a slot (fail open). The daemon then sends
  `process.slotWaiting {…, retaken: "slots-added" | "room" | "retry"}` once (`slots-added` when the
  slot budget is above the one the wait first saw) and the strip says "Slots were added on <host> —
  starting" ("A slot is free on …", "Retried on …") until the place next moves.
- **Retry now** on the strip sends `fleet:retry {allocationId, sessionManagerId}`, relayed like Cancel
  to the daemon holding the hold → `fleet.retry {allocationId}` → `{retaken, why, position?, freeSlots?,
  needSlots?}`. It polls the machine at once and re-takes by the same rule without the grace; with no
  room it answers `why: "no-room"` and the place is kept ("No free slot yet on <host> — kept its place
  (2nd in line)"). The window may retry any wait; a terminal only its own.
- **Start again.** A spawn refused `slot-cancelled` (cancelled by the user, from the window or by its
  agent, expired, its holder gone) is kept by the daemon (`RefusedSpawns`: its request's own
  parameters minus correlation id, geometry and caller token; 64 records, 24h, in memory) and the
  refusal carries `{reason: "slot-cancelled", why, respawnId}`. The block's info note carries the
  `respawnId` (`startAgain`), in the store, so a desktop switch keeps it; "Start again" opens a fresh
  block under the same owner whose spawn sends `respawnOf: <respawnId>` and the daemon runs the request
  IT kept — command, arguments, directory, BEAGLE_ environment, secrets by name — through the ordinary
  `process.spawn` path, so it waits for a slot again. A record is taken once, by the client it was
  refused to (the GUI's bridge survives a page reload); one the daemon no longer has (taken, aged out,
  the daemon restarted) answers `respawn-gone`. A refused spawn is not part of the console history, so
  a page reload does not bring the ended block back, and with it goes its button.
- **Fail open.** No tman → starts at once (`no-tman`, said once in the log). tman refuses the hold
  (an older tman with no `agents` queue, a bad label) → starts at once. The gate never stops work.
- **Queue wrap.** A spawn whose caller says `launch: operation|template|rerun` (bctl `op start`
  sends `operation`) runs as `tman run [--queue q] --label kind=<kind> --label owner=beagleterm
  --label btop=<token> -- cmd args` where the host has tman. The kind is the caller's, else inferred
  (`FleetKinds.Infer`). `launch: rerun` is a press of Rerun on a check; it has nothing to do with `rerun: true`, which
  asks for a re-run after the server stopped. tman, fleet-run and bt-e2e are never wrapped; a command the user types never
  has `launch`.
- **Long-lived launches book as services.** One decision, `LaunchBooking.IsLongLived`: the starter declared it
  (`process.spawn {longLived: true}` — `bctl op start --service`, run_command `long_lived`, `bctl serve run` /
  serve_run), or it is a server the serve detector recognises (`python3 -m http.server`, `npx serve`, a serve-like
  entry of its folder). Such a launch adds `--service --cores 0.05 --mem 64` (where tman has the flags): it never
  queues and holds nearly nothing until tman's own measurement raises the floor. A served folder booked as a finite
  run held 1 core and 1 GB of a 2-core queue for 35 hours. Every other launch keeps the booking tman measures.
  Since a service skips the queue, the over-use check holds it to what a service is (Over-use, "A service booking").
- `fleet-gate "off"` and `fleet-wrap "off"` in `server.kdl` switch these off while the daemon runs ([live settings](../design/live-settings.md)); so do
  `BEAGLE_FLEET_GATE=off` and `BEAGLE_FLEET_WRAP=off` at its start. `BEAGLE_FLEET=off` switches the whole fleet part off.
- **E2E.** `start-backend.ps1 -FakeTman` (passed by `start-backend-e2e.ps1`) sets `BEAGLE_TMAN` to
  `tests/playwright/fixtures/fake-tman/tman(.cmd)` and `FLEET_MACHINES_FILE` to the one-machine
  inventory beside it. The fake answers "no tman" until `tests/fleet-allocation.spec.ts` writes its
  `scenario.json` (a full `agents` queue), so no other spec is gated. The fake behaves as tman up to
  0.8.1 (a waiter keeps the slot budget it started with; `agentsSlots` in the scenario is the budget,
  `admitDelayMs` delays an admission so the strip's words can be seen) and logs every booking to
  `holds.log`, which is how the spec sees a re-take. The wire contract is pinned by
  `tests/fixtures/fleet-snapshot.v1.json`: `FleetSnapshotContractTests` (what the daemon writes) and
  `fleet-contract.mounted.test.ts` (what the panel draws from it).

## Over-use

Booking is voluntary: a run that booked 2 cores can start a tool that uses every core on the machine
(measured: five `dotnet build/test` runs booked at 2 peaked at 6.7-8, load 132 on 12 cores). The
aggregating daemon checks for it (`Fleet/FleetOveruse.cs`, started by `FleetAllocations.StartOveruseCheck`;
`fleet-overuse "off"` in `server.kdl` stops it taking up anything new). It reaches core only through generic seams, never by
name: its questions through the surfaces' daemon-question registry
(`SurfaceRpcHandler.RegisterDaemonQuestions`, which reserves its id prefix and routes the window's
answers to it), its notes through `MessageRpcHandler.SendFromDaemonAsync` (the sender name is a
parameter), its event type through `[DaemonEventType]` (`EventTypes.Catalog`), and its Inbox item
through `review-homes.ts`, where the Fleet store registers the panel as the home of its questions.

**A service booking** (`OveruseRule.ServiceOver`). `tman run --service` skips the queue at a floor of nearly nothing,
so a build booked that way jumps every waiter; a docs line does not stop it. A run tman reports as a service is
therefore held to what a service may use — `max(its floor, 0.5 core)` and `max(its floor, 512 MB)`, no 1.5×/+2
margin — and once it has been over that for 2 minutes (`ServiceOverFor`) somebody has to step in by that alone
(`NeedOf`'s `service-over`, after the three harms): its agent gets a note saying it was booked as a service and to
run it without `--service`, and the user is asked if it goes unanswered, as for any incident. A service that
**exits on its own within 10 minutes** (`ServiceShortLife`) having used at least 5 cpu-seconds and a quarter of a
core on average (`BuildShapedService`) did a build's work: its agent's mailbox is told once (there is nothing left
to stop, so nobody is asked) and a `fleet.overuse` event `service-flagged` is emitted. A server started and stopped
uses next to no cpu, a dev server's start-up stays under the mean, and a server that ran longer is not minutes.
"On its own" is read from tman's record of the end (`tman status <id> --json`, `OveruseRule.EndedOnItsOwn`): an exit
nobody caused. A service its owner stopped — `tman kill`, a Ctrl+C, a SIGTERM or SIGKILL (exit 130/137/143) — or that
tman ended (a limit, a reap, a move) is not flagged however busy it was: a dev server killed after the E2E run it served
did a service's job. A record that cannot be read concludes nothing, and nothing is flagged.
Both kinds go on the snapshot's `serviceFlags` (`FleetServiceFlagWire`: `over-limit` | `build-shaped`, the last
24 h, at most 64), which `bctl fleet top --json` carries for the fleet state review. A third kind there is not about a
service: `unproven-process` is a process left behind on the aggregating computer whose owner BeagleTerm could not prove
(`runId` is `pid N`, with a `reason`). It is left running and nobody is asked: the fault is a server that lost track of a
terminal. On another host `bctl procs leftover --host H` lists them. A fourth, `unproven-leftover`, is something on that
computer's disk that may be left over but can't be proven to be, or could not be removed, or a temporary folder in which
things go by their age alone since nothing says whose they are (`runId` is its path, with a `reason`); on another host
`bctl cleanup --host H` lists them ([disk-cleanup](disk-cleanup.md)).

**Detection** (`OveruseRule`, the one policy class). Every running tman run except holds, reservations,
the `agents` queue and agent/subagent kinds is measured on every poll of its machine. The cores measure is
the run's MEAN cores over the interval since the previous poll — tman's `cpuSeconds` delta over the elapsed
time — because `currentCores` is a single 1-second sample a compile burst can spike; `currentCores` is used
only for a run's first reading. Memory is tman's `currentMemMb`. A reading is over when EITHER

- cores > `max(booked × 1.5, booked + 2)` — both margins, so a 1-core booking is not flagged under 3 cores,
  a 2-core one under 4, an 8-core one under 12 (and a run booked at 0 is held to 2); or
- memory > `max(bookedMem × 1.25, bookedMem + 512 MB)` — only when it booked memory.

**A nested run is charged to the booking it runs in** (`OveruseRule.Subjects`). A `tman run` started inside
another run's tree — every `go`/`dotnet` of a fleet-run goes through the tman shims, which make one — carries
tman's `parentId` and books nothing of its own. Judged alone it read "2.9 cores against 0 booked", an incident
against a run that was well inside its fleet-run's 8 cores. So the check follows `parentId` to the outermost
listed run and judges that booking with everything nested in it: its use is the larger of the outer run's own
measure and the sum of its running nested runs' (cores, `cpuSeconds` and memory alike), so it does not matter
whether tman's tree of the outer run holds the nested ones — nothing is counted twice. A run nested in a running
nested run is inside that run's tree (a fleet-run's `tman gate` and the gate's shimmed `dotnet test`), so only the
nested runs nearest the outer one are summed; adding both read 8.9 cores against 2 booked for work its scope held to
4.5 (runner-a, 2026-12-19). One whose nested parent is no longer running stands for itself. The outer booking may
be an admitted hold (`fleet-run hold -- <cmd>`): tman measures nothing for a hold itself, so a hold is judged
only once a run is nested in it. A run nested in an agent's slot belongs to that slot and is not judged; one
whose parent tman no longer lists is judged on its own. The note to the agent says how many runs were nested.

**A run tman does not know is nested is found by its process tree.** tman learns a parent only from
`TMAN_RUN_ID`, and a script may clear it on purpose: five's `admit-test.sh` runs under a `test` alias that books
nothing and starts the work with `env -u TMAN_RUN_ID tman run --queue default --alias test-run`, so the work
queues for its own booking. tman records no `parentId`, yet its tree of `test` holds every core `test-run`
uses — and `test`, judged alone, was "9 cores against 0 booked" (343 questions in a day on runner-a and
runner-b). So when a run on a machine turns suspect, the check reads the ancestry of every listed run's
runner (`IFleetOveruseHost.AncestorsAsync`: core's `ProcChain` over the machine's tman transport, one read per
machine, remembered for each run's life) and takes the nearest ancestor that is another listed run's process
or runner as the run whose tree holds it (`OveruseRule.Enclosures`). Until that read is done no run on the
machine starts an incident. A run so held that books nothing is nested exactly as if tman had said so; one with
a booking of its own is judged against it, and its use (cores, `cpuSeconds`, memory) is taken OUT of the
run whose tree holds it, which is judged on what is left. A machine whose processes cannot be read (Windows,
out of reach) is judged on tman's nesting alone.

**A run in two queues is booked at its own queue's booking.** `--also-queue` admits a run in its machine
queue and in a slots queue at once, so `tman queue --json` lists it twice under one id: its booking (`default`,
3.7 cores / 8 GB) and its slot (`five-pg`, 0 / 0). The snapshot kept whichever queue was listed last and read
every five `test-run` as "booked 0 cores/0M"; it now takes the entry in the queue `tman ls` names, else the
larger (`FleetAggregator.Booking`).

An episode (an **incident**, id `ov-<12 hex>`) starts when every reading has been over for at least
**60 s** across at least 2 polls, and ends after 2 readings in a row under both, or when tman stops listing
the run (an unreachable machine ends nothing). One incident per offence; it re-arms once it ends. A machine
with a suspect run is polled at the full remote rate (15s), even when nobody looks at the fleet.

**When somebody has to step in** (`OveruseRule.NeedOf`, the one place that decides it). Some over-commitment is
expected, so being over a booking is not by itself a reason to message anyone: the incident is recorded (its
events) and drawn in the Fleet panel, nothing more. Somebody is messaged only while one of these holds, and
every note and question says which, with its numbers:

| `need` | when | limit, and where it comes from |
|---|---|---|
| `waiting` | the excess keeps another run out of the queue (`KeptOut`: it does not fit what is free, and would if the runs over their bookings gave the excess back) | one run kept out for 5 minutes (`WaitLimit`): tman's own starvation bound; three in four waits on the busiest runner were over in under 4 |
| `slowed` | tman reports pressure on what the run is over on (`host.pressure`: jobs losing time waiting for memory, or CPU queues with heavy switching — never high use alone) | 2 minutes without a break (`SlowedFor`): of eight recorded pressure periods five were blips of 75 to 115 s, and three lasted 147 s, 449 s and 81 minutes |
| `oom-risk` | the run is over on memory, and the machine has under a tenth of its memory available, or less than the run has already grown past its booking | `OomAvailableShare`: the runner with the least to spare never had under 47% available in a working day. Where tman does not report the use: twice its booking and a quarter of the machine |

`oom-risk` is the **severe** one, and starts an incident on the first reading that shows it, without the 60 s. The
limits were set by replaying one week of a real fleet (2026-12-14..20, 1,186 incidents, 1,031 of which messaged
somebody under the previous rule).

A run whose waiters would not fit either way, or fit already and wait for their place in line, is not what they
wait for. Load nobody booked, and a machine slowed with no run over its booking, are not over-use.

**Whose run** — the agent first. A terminal of this daemon named by the run (`FleetOveruse.ResolveOwner`:
its `btproc` label, the snapshot's owner `btop`, the one agent terminal with its Claude `session`, the one
named by its `agent` / `parent` label; ambiguous is none). For over-use, a run that
carries only a name or a session is traced. An operation that has ended still names the agent that started it. Else core's provenance ([provenance.md](provenance.md)):
the origin the snapshot already carries (`FleetOrigins`), else `provenance.of {host, run}` asked now — which
finds a terminal on this daemon or on another host the window reaches (by its `origin` label, its process
ancestry, or back through ssh). That is how a run started with a raw `ssh runner 'tman run …'` still reaches
the agent that typed it.

**Telling the agent** — always before the user, from "BeagleTerm fleet". A terminal here: idle → the whole note typed as one line;
busy or at a `needs-input` prompt → its mailbox now and one typed nudge when it is next idle (at most one
typed line per incident). A terminal on another host: its mailbox, relayed through the window
(`MessageRpcHandler.SendFromDaemonToHostAsync`, the same relay as cross-host mail). The note gives the
incident id, booked against used (cores and/or memory), how long, why somebody has to step in, and the options with exact commands:
kill it (`tman kill <id>` on the machine, or `bctl fleet cancel`); let it finish; fix future runs (cap
the tool to `$FLEET_RUN_CORES` — `dotnet -m:N`, xunit `maxParallelThreads`, vitest `--maxWorkers`, `jest -w N`,
`cargo -j`, `go -p`; a `maxWorkers` in the project's jest or vitest config, such as `'100%'`, overrides the
environment, so it is changed there or overridden by the flag — or book what it needs, `fleet-run --cores M --mem G`); kill and restart it fixed, which pays when
most of the run is still ahead (the note says how long it has run).

**What in the project ignores the booking** (`FleetCaps`). Before the note goes out the daemon runs `fleet-caps`
(dev-setup's scanner, beside fleet-run on every Linux machine) on the run's own machine, in the run's project
root (tman's `projectRoot`, else its `cwd`; kept on `TmanEntry`, never on the wire), through that machine's tman
transport (`ShellFor`, a fixed script on stdin, the root as its one argument, which must be a plain absolute
path). Its findings — a jest `maxWorkers: '100%'`, Playwright's unset `workers` (half of `os.cpus()`), an xunit
`-1`, each as `file:line: tool setting value [severity]: why. Fix: …`, the low ones dropped, at most six — ride
in option (3) with `fleet-caps <root> --fix`, which applies the mechanical fixes; the user's question says how
many were found. Once per incident, only when there is an agent to tell, bounded at
`FleetCaps.Timeout`; no scanner, a Windows machine or any failure leaves the note as it was, still naming
`fleet-caps <checkout>`. The scan is cached and recorded on that machine (origin `overuse`).

And how to answer:

    bctl fleet overuse reply <incident> --action killed|finishing|fixed-future|restarting|needs-user [--note …]

(MCP `fleet_overuse_reply`; RPC `fleet.overuseReply {incident, action, note}`, forwarded through the window
from another host's daemon). Only the run's own terminal may answer, by the rule that lets it cancel the run
(`FleetRpcHandler.IsCallersRun`), or the user's window; the incident's id and names on the run play no part in it. The run is a
terminal's own when its label, owner or origin names that terminal, or a process that terminal provably started: an agent's `op start` is
a process of its own, and the daemon records who started it from the token the start presented (`ProcessRpcHandler.StartersOf`). For a
terminal on another host its own daemon says so, in the run's origin (`provenance.describe`, `startedBy`). Anyone else is refused as
`not-yours`, with the name of the terminal that may answer where this host knows it. The note goes to the nearest agent over the operation (`AgentOver`), since an
operation reads none; a run that only carries an agent's name is traced first. A reply from the run's terminal or the user to an incident
that has ended is accepted and changes nothing.

**Asking the user** — only when the agent cannot or does not deal with it (`FleetOveruse.EscalationOf`). The states of an incident are generated from
the model that tests them, [overuse](../states/overuse.md); [overuse-escalation-race](../states/overuse-escalation-race.md)
is the question against the agent's reply, and [machine-poll-race](../states/machine-poll-race.md) the polls it reads.

| why (`escalated`) | when |
|---|---|
| `needs-user` | the agent answered `needs-user` |
| `no-reply` | no answer 5 minutes after it was told |
| `not-killed` | the agent answered `killed`, and 5 minutes later it is still running and over |
| `oom-risk` | severe, and still so a minute after the agent was told, whatever it answered |
| `no-agent` | nothing traces the run to a terminal BeagleTerm can reach |

All but `needs-user` hold only while somebody has to step in (`need`): an agent that stays silent about a run that
no longer harms anything is not escalated, and a question already up is withdrawn when the harm ends (one the agent
asked for with `needs-user` stays). Harm that comes back gives the agent its 5 minutes again, and the note
again when the last one is that old. `finishing`, `fixed-future` and `restarting` are the agent handling it: the
user is not asked (unless severe).
One question per incident — a daemon-owned markdown surface (consent carrier) under the Inbox's Needs you, on
the agent's terminal here, else on `fleet-overuse`, which the Fleet panel shows — with **Kill it now**,
**Let it finish** and, when the run's process is known, **Raise its booking to N cores / M** (a
`tman hold --running --pid <run pid> --cores … --mem …` on that machine, labelled `overuse=<incident>`, which
lasts as long as the run, so the queue stops admitting work into room it does not have). One is marked
recommended: kill a severe run; let a run finish whose agent said finishing / fixed-future / restarting;
otherwise raise its booking (kill when its process is unknown, or when other work is what waits: a larger
booking lets nobody in). The answer is final for the incident; an
incident that ends first takes its question down.

**Harms nothing: nobody is messaged** (`FleetOveruse.AutoHandlingOf`, the one rule). While no `need` holds:

- **Raised** when there is no agent to tell, a raised booking adds anything (a hold on a machine tman cannot measure, as for the Raise
  choice) and its machine has room: nothing waits in its queue, and the queue's free cores and memory hold the
  raise (`OveruseRule.HasRoom`). The booking then follows the excess and ends with it like any raise.
- **Watched** otherwise: left running, stage `watching`. For an ordinary run there is nothing to book — tman
  already charges it what its tree uses — and a hold whose raise has no room yet is raised once there is.

Either way it is logged (`fleet.overuse: … without asking` / `… left running and watched`), announced, and
marked on the run in the Fleet panel with `auto: true` ("booking raised automatically", "harms nothing, nobody
messaged"). If it starts to harm something its agent is told then, or with none the user is asked; a raise
already placed stays.
An incident nobody was told about can still be answered (its id is on the run in the Fleet panel and in its
events), and the answer counts as a told agent's would: `needs-user` asks the user at once, `killed` with the
run still over 5 minutes later asks them (`not-killed`), and the other answers stand the incident down. Only
`no-reply` needs a told agent: nobody else is expected to answer.

**Load nobody booked.** tman reports `unattributed` PER QUEUE: the host's load less the runs admitted in
that queue. A queue that admits nothing (runner-a's `rust-test`) therefore reports every booked core as
nobody's, and the check read the first queue listed. The machine's figure is now the smallest queue's
(`OveruseRule.MachineUnattributed`: every queue's is at least the true one). It is measured the same way;
large is `max(4, 25% of the machine)`. Sustained, it is a `fleet.overuse:` log line and a `started` /
`ended` event — never a question, since its only answer was OK — and the run question mentions it when
large. What it is on runner-a is mostly outside any run's tree by construction: the shared Postgres container
five's tests use (a child of `containerd-shim`), CI, and services.

**A run far over its predicted time** (`Fleet/FleetLongRuns.cs`) is the time half of the check. A run inside its
booking can still hold the line up: booked for the eight minutes its history shows, it runs for an hour. Once a run has
taken three times its predicted time (`predictedWallSeconds`, from at least 3 earlier runs) and at least 10 minutes, while
another run has waited 5 minutes or more for room that this run holds (`OveruseRule.KeptOut`; its booking, or where admission
is by measure what it uses and may still take), the agent that
started it gets one note, typed when it is idle and in its mailbox otherwise. The note says how long the run has taken,
what was predicted, how many runs wait and for how long, and how to end it. It needs no answer, the user is never asked and
nothing is ended. A note that reaches nobody is tried 5 times, a minute apart, and then only recorded. Services, holds and
nested runs are not held to a time. A machine that stops answering does not make its runs new: the agent is not told twice
([long-run-note](../states/long-run-note.md)). What was told is not kept over a restart of the daemon, so a run that
goes on past one can be named once more.

**Observable**: a `fleet.overuse` bus event per step (`started`, `told`, `nudged`, `replied`, `asked`,
`left`, `watching`, `raised`, `cancelled`, `ended`, and `long-run-told` / `long-run-untold` for a run far over its
predicted time; [events.md](events.md)), a `fleet.overuse:` daemon log line per
step, and `overuse {since, booked, measured, stage, owner, incident, reasons, bookedMemMb, memMb, need, severe,
reply, replyNote, escalated, ownerAddress, auto}` on the run in the snapshot, drawn as a marker on its row that
follows the incident: `over booking: 11/1c · agent notified` → `· agent replied: finishing` → `· asked you`.

A **lease** held by a command that does nothing gets the same treatment (its agent first, the user only if it merits):
[A lease that looks stuck](fleet-leases.md#a-lease-that-looks-stuck).

## Holds

A hold is a tman booking BeagleTerm supervises, labelled `kind`, `agent`, `parent`, `owner=beagleterm`,
`bthold=<id>`. Locally it is `tman hold … --pid <daemon pid>` — with `--wait --json` where tman has
them, so tman owns it and `tman release <id>` (else `tman kill`) ends it; on an older tman it is a
long-running `tman hold` child that the daemon kills. Remotely it is a long-running ssh process plus
`tman kill <id>` on release. A hold ends when its owner terminal exits, on unreserve/cancel, or when
tman stops listing it.

**A reservation made from the window** (`fleet:reserve`, no process) is owned by the window's
connection to the daemon and ends when that connection does.

A reservation has no TTL unless it asks for one, so none may outlive its terminal. A terminal that exits while it reserves
leaves none behind: here the daemon looks again once the hold exists
([reservation-exit-race](../states/reservation-exit-race.md)). For another machine
([reservation-forward-race](../states/reservation-forward-race.md)):

- The terminal's daemon records the request before it asks. When the terminal has gone, every window it is attached to, now or
  within 24 hours, is asked to give back what it held. The daemon that takes over in a live upgrade does the same for the
  terminals it adopts; give-backs that no window had carried by then are lost.
- A window that cannot hand a grant over (its link is down, or the terminal was already told that it failed) gives it back.
- The aggregator takes back what it grants to a window that is no longer connected.

## RPCs and reasons

`fleet.allocation`, `fleet.subscribe`, `fleet.unsubscribe`, `fleet.reserve {machine?, kind, queue?,
cores?, memMb?, slots?, reason?, wait?, waitMs?}` → `{allocation}`, `fleet.unreserve {allocationId |
all}` → `{released}`, `fleet.cancel {allocationId, machine?, force?}` → `{cancelled}`, `fleet.retry
{allocationId}` → `{retaken, why, position?, freeSlots?, needSlots?}` (a hold of this daemon only; never
forwarded), `fleet.stats {days?}` → the efficiency view (above). Identity is the
token, as for leases; `force: "user"` counts only from the window. New reasons: `force-required`,
`no-tman`, `not-here`, `refused`, `cancelled`. Bus events: `fleet.waiting`, `fleet.admitted`,
`fleet.ended`, `fleet.cancelled` ([events.md](events.md)).

## The queue: false bottlenecks, start-now, priority

tman 0.24 measures the room a machine really has. The snapshot carries what it says, read as reported
(`TmanJson.QueueingOf` / `MeasuredOf`):

- per queue, `measured` (`mode`, and `closed` — the pressure guard's reason, or null); per machine, `trustMode`
  (the queues' `mode`). tman's free, in-use and to-come figures are read but not sent: they move on every poll,
  and each change of the content is a new `rev` pushed to every window;
- per waiter, `priority`, `measuredSince`, `startNowAt`, `startNowBy`, `waitingOn`, `predictedMemMb`,
  `predictedCores`, and tman's `predictedStartAt` as `estimatedStartAt`; per running job, tman's
  `predictedEndAt` as `estimatedEndAt` (only while the run's history speaks: 3 runs or more, and not yet past its
  usual length; to any other run tman gives its age again, an end that never comes nearer; a service has
  neither a usual length nor an end, so it only shows how long it has been up), `toComeMb`,
  `restPeakMb`. (`waitedSeconds` is not sent: it moves on
  every poll; the wait is `queuedAt`'s age.)
- `bottleneck`, the daemon's verdict on a waiter (`FleetAggregator.BottleneckOf`): `false` when tman says it
  fits by measure (`measuredSince`), `shortage` when tman measures the machine and its memory or cores do not fit,
  or the guard has the queue closed; absent where nobody measured (an older tman, trust `off`: full bookings prove
  neither), for a wait on a slot, and for a run that only waits its turn. `waitReason` still says what is full.
- `actions` gains `start-now` and `prio` on a waiter whose tman reports a priority, while its machine answers.

**When a machine does not answer, or answers badly.** A poll that fails, times out or brings something that is not a
queue report (cut off mid-answer, no `queues`) keeps the machine's last report as `stale` once; a second one in a row,
30 s or more after the report, makes it `unreachable` with no queue: within 90 s while the fleet is open, 3 minutes
otherwise. The back-off's own waits never lengthen that. A stale machine's waiters are drawn dimmed under a line saying since when it
has not answered, and offer no start-now or priority; asked anyway, the daemon answers `unreachable`. A project's
priority goes to the machines that answer. A field of the wrong type reads as absent, and an older tman's waiters
simply have no badge and no controls. The view draws 20 waiters a project (false bottlenecks first) and the rest on
"Show all". tman's predicted times are sent in whole minutes, so a quiet fleet's `rev` holds still.

`fleet.startNow {machine?, allocationId, reason?, force?}` → `{changed, waitingOn, unproven}` (`unproven`: why the request was taken without the window's proof, so the queue may still hold the run back; else null) runs `tman start-now <id>
--reason R --json` on the run's machine. `fleet.prio {machine?, allocationId, priority, force?}` → `{changed}`
runs `tman prio <id> <n> --json`; `fleet.prio {repo, priority, force?}` → `{changed, future}` runs `tman prio
--label repo=<repo> <n> --json` on every machine that answers, then `fleet-run prio --project <repo> <n>
--json` on the inventory's hub so the project's future runs carry it (`future: true`; false when there is no
hub or it did not answer). tman's exit 3 is `not-found`; a run no longer waiting is `not-waiting`.

A tman that holds a window's public key (`host.takesWindowGrants` in its queue report) refuses a start-now that would
delay a protected waiter: exit 5, answered as `would-delay` with the run it names, how long that has waited and when
room is expected, all as durations. Only the user's own window passes that, and `window: true` is a claim, so the
window proves it. It sends `signsGrants: true`; the daemon answers `grant-needed {host, run}`; the window signs a
grant for the run its page named and asks once more with `grant`, which the daemon writes to `tman start-now … --grant
-` on stdin. A grant is for one run on one machine, once, within a minute (`WindowGrantKey`; the format is tman's
`WindowGrant`). It is never an argument, never logged and never forwarded between daemons. The private key is sealed
in the instance's data directory (`window-key/`) under the platform's key store; `window-key/window-grant.pub` is the
line each machine needs in `~/.tman/window-keys`. The window offers it to every other host it is connected to
(`fleet.windowKey {publicKey}` → `{state}`, window only), whose daemon puts it in when tman is set up there and has no
key file yet (`added`). A file that is there is never changed: it has the key (`present`), or the window tells the user
that the host trusts another window's (`other`), that others may write the file, which tman then ignores
(`not-private`), or that no key in it can be used (`unusable`). To change the key, remove the file on that host and connect again. The window's own computer is not
offered one. Only the desktop window on Windows signs
in this version (`MessageRouterOptions.SignsWindowGrants`). The dev server, the web host and a window without a readable
key ask unsigned.

The rule
(`FleetQueueControl.Refusal`, `StartRefusal`, `PrioRefusal`, `ProjectRefusal`): the window may do anything, with `force: "user"` on what is not
its own; an agent may lower its own run (the proof `fleet.cancel` uses) or its own project.
Raising, and starting a waiting run now (`start-is-the-users`), are the user's: an agent sees its own run waiting, not whose place it takes. A run is lowered against the priority
its machine reports when asked (`not-lower`, `priority-unknown`).
A run is an agent's own when its terminal started it (the run's `btproc` label, its wrap or its origin), or started the operation that did,
also once that operation has ended (the last 4096 are remembered, until the daemon restarts). An agent session plays no part
in it. That is for a terminal of the aggregating daemon. A terminal on another host is proved by its own host's
daemon and relayed by the window, and owns the runs whose `origin` names that host and that terminal, both as the
window says them. The host is compared by the id its daemon keeps (the window learns it when it connects), so an
alias or a second route is the same host; where an id is not known, by the window's address for it. A run whose
origin has no host is looked up once more when such a terminal asks, and is nobody's but the user's if that finds none.
Only the run's own terminal or the user's window may answer, cancel or lower it (an agent may also lower its own project as a whole); a request without a proven terminal is refused on its own host (`no-identity`).
Its own is what the daemon knows, never what the request says: the project its terminal is filed under (a remote
agent's is written by its own host's daemon, `callerProject`, and believed only through the window), or a live or
waiting run of its own with that repo label; any other is `not-your-project`. Lower means at or below the project's
priority now (fleet-run's `priorities` file, read on the hub) and that of every waiting run of it (each answering
machine is asked again; a stale machine's last report counts), else `not-lower`. When either cannot be read, or the
inventory names no hub, the answer is `priority-unknown` and nothing is sent. A machine already `unreachable` has no
known waiters, so they are not compared. Both are forwarded through the window like `fleet.cancel` (plane `allocation`).

The window shows the queue by project in the Fleet panel, and the state review's notices
(`state-review-false-bottleneck-<host>`, `state-review-shortage-<host>`) as banners there and under the notice
in the Inbox (core's `post-extras` seam), with Start now for the runs it means and Open the queue.

## Subagents (opt-in)

The beagleterm plugin's `hooks/hooks.json` runs `bctl fleet hook pre-agent` before every
Agent/Task tool call and `bctl fleet hook subagent-stop` on SubagentStop. They do nothing unless
`BEAGLE_FLEET_SUBAGENTS=1` and the agent runs in a BeagleTerm terminal. Pre-agent reserves a
`subagent` slot for the terminal and waits (`BEAGLE_FLEET_SUBAGENT_WAIT`, default 10m); stop releases
the oldest of that session's (the two events share no id). Every failure exits 0: a hook never blocks
the agent.
