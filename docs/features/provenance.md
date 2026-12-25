# Process provenance

"Who started this?" for any process on any host BeagleTerm can see: the terminal, its agent, its project, its
pane and desktop, and how that was found. The fleet panel shows it on every run and hold ("started by story ·
claude %6"); `bctl provenance`, the `provenance_of` MCP tool and the over-use check ask it.

## Stamped at the source

Every terminal a daemon starts (`SessionManagerInstance.SpawnProcessAdmittedAsync`, `SessionHostTerminal`) gets,
after the caller's variables so none can shadow it (`Provenance/OriginStamp.cs`):

- `BEAGLE_ORIGIN=<host>/<processId>` — the daemon's machine name (lower case, label-safe) and the terminal's id;
- `TMAN_LABELS=origin=<host>/<processId>` — so every `tman run` started from the terminal, and every fleet-run
  (which carries `TMAN_LABELS` to its runner and adds its own `btproc`/`session`), is labelled with no effort.

Only the terminal is named. Its agent, project and pane are not known when it starts (an agent starts inside it
later; a `cd` changes the project), so they are asked of the daemon that runs it, live. The keys fleet-run adds
itself are not used: tman refuses a key given twice in `TMAN_LABELS`. The value REPLACES whatever `TMAN_LABELS`
the daemon inherited — on 2026-12-06 one leaked from an ssh session into a host's systemd user manager and
relabelled a service; a terminal's value names the terminal, and services unset it.

## The rule (`ProvenanceResolver`)

In order:

1. **label** — the run's labels: `origin=<host>/<processId>`, else fleet-run's `btproc=<processId>`.
2. **ancestry** — the process's environment on its host: `BEAGLE_ORIGIN`, else `BEAGLE_PROCESS_ID` (a terminal of
   that host's own daemon), else an `origin` inside its `TMAN_LABELS`.
3. **ssh-socket** — its `SSH_CONNECTION` (else `SSH_CLIENT`): the client address and source port of the ssh
   session it arrived on. The BeagleTerm host owning that connection finds its ssh client and the terminal whose
   tree holds it. An ssh client that is itself under an ssh session (ssh → ssh) is followed to the next host, at
   most 4 hops.
4. **unknown**, with the chain read so far and why.

The decision is taken on the NEAREST readable process's environment (the process, then its tman runner — a
queued run has no process yet). Environment is inherited, so it survives a reparent or a detached runner; and sshd
starts each session with a fresh one, so what the process carries describes the segment after the last ssh hop,
while an ancestor's variables can only be older.

## Reading a host (`ProcChain`)

One POSIX sh script, fed to `sh -s -- <pid>…` on stdin, walks each pid's ancestors (≤ 32) through `/proc` and
prints pid, parent, command name and only `BEAGLE_ORIGIN`, `BEAGLE_PROCESS_ID`, `TMAN_LABELS`, `SSH_CLIENT`,
`SSH_CONNECTION` — never a command line or a token. The daemon's own host runs it locally; a fleet machine runs it
over the machine's own tman transport (`ITmanTransport.ShellFor`: ssh as one bare `sh -s -- …` line, `wsl.exe`, or
this host), registered by fleet code through core's generic `IProvenanceSource`. A process of another user has an
unreadable environment and counts as carrying nothing. macOS has no `/proc`: unknown.

## Finding the ssh client (`SocketOwner`)

`/proc/net/tcp` and `tcp6` give the established connection with that local port, remote port and (with
`SSH_CONNECTION`) both addresses; the process holding a descriptor `socket:[inode]` owns it. Linux only: a Windows
daemon answers not-found (`GetExtendedTcpTable` would do it; not built). An ssh `ControlMaster` multiplexes many
sessions over the master's one connection, so the answer is the master's terminal — the first session's, which
may not be the one that started this run.

## Across hosts: through the window

Daemons never talk to each other. A described terminal also names who provably started it (`startedBy`, nearest first) and the agent among
those to tell about what it runs (`agentOver`): that is how a run started by an agent's operation on another host is that agent's.
`provenance.describe` (a terminal by id or pid) and `provenance.bySocket` (the
client end of an ssh connection) answer for THIS host only (a live process of this daemon, or a tab whose shell is
one of its session managers: a desktop recorded here can show another host's terminals, so a row is no proof); one this daemon cannot answer goes to ONE window as
`provenance.forwardRequested {forwardId, op, params}`, which asks every other host it holds a live bridge to at
once and answers `provenance.forwardResult` with the first that found it, labelled `hostKey` — how the window
reaches that host, so `<hostKey>/<processId>` is a message address. No ip-to-host mapping is needed: the socket
itself (address, port, server address, server port) is what identifies the client. A `provenance.of` for a host
this daemon cannot read goes to the window as op `of`, which asks the daemon beside it (the one reading the
machine inventory), marked `relayed` so it is never forwarded again.

## API

- `provenance.of {host?, pid? | run?}` → `{method, originHost, processId, paneAddress, name, agent,
  project {key, name}, desktop {id, name}, hostKey, chain [{host, pid, comm, via, detail}], note}`. `run` is a
  tman run id (or a unique prefix of 6+).
- `bctl provenance <host> <pid|run-id> [--json]` (`.` is this host); MCP `provenance_of {host, pid | run_id}`.
- Fleet snapshot: `origin {method, host, processId, pane, agent, project, name, hostKey}` on every run and hold
  (`Fleet/FleetOrigins.cs`: each tman run traced once in the background, ≤ 3 at a time; an unknown is retried after
  10 minutes, 3 tries, and at once when a terminal on another host asks to control it; a BeagleTerm hold is its
  holder). The window also gives the aggregating daemon the id of the host's own daemon, for deciding whose run it is;
  the snapshot does not carry it.

## Optional: carrying the origin over ssh

Nothing above needs ssh configuration. A host whose sshd `AcceptEnv`s `BEAGLE_ORIGIN`, with `SendEnv BEAGLE_ORIGIN`
on the client, makes the origin arrive as an ordinary variable and step 2 answer without a socket lookup. Opt-in;
BeagleTerm never edits ssh configuration.

## Acceptance example: bookworm-r4n

tman run `8fa04d6258edba86` on buildhost3 (`bash r4n.sh`) had no labels and no agent session: the agent launched it
with a raw `ssh buildhost3 'tman run …'`. Its environment carries `SSH_CLIENT=100.64.0.12 <port> 22` — the hub. The
hub's daemon finds the `ssh buildhost3 …` client holding that source port; its parent is the claude in
`~/work/personal/story`, pane `%6`: `method: ssh-socket`, started by story · claude %6.
