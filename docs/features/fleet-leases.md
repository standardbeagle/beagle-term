# Fleet leases

Agents share some machines: two runs of the Windows E2E suite on one box break each other. A
**lease** is a turn on such a machine. Linux build runners are booked by `fleet-run`, not here.
What every machine's tman runs, and the agent slots BeagleTerm takes, are in
[fleet-allocation.md](fleet-allocation.md); a lease is one kind of allocation there.

| Piece | Where |
|---|---|
| Lease table (FIFO, name or kind, capacity, TTL) | `src/BeagleTerm.SessionServer/Fleet/FleetLeaseTable.cs` |
| Which daemon owns it | `src/BeagleTerm.SessionServer/Fleet/FleetHome.cs` |
| Leases on disk (the owner's restart) | `FleetLeaseFile`, `fleet-leases.json` beside the resource list |
| `fleet.*` RPCs, identity, forwarding | `src/BeagleTerm.SessionServer/Fleet/FleetRpcHandler.cs` |
| Resource list on disk | `FleetResourceFile`, at `BeagleTermPaths.FleetResourcesPath` (`<data dir>/fleet-resources.json`, per instance) |
| Window relay of a remote daemon's request | `src/BeagleTerm/App/Handlers/DaemonDesktopBackend.Fleet.cs` |
| Dock section | `FleetMessageHandler` (`fleet:status`, `fleet:release`), `stores/fleet-leases.svelte.ts`, `DockSidebar.svelte` |
| CLI, MCP tools, skill | `tools/bctl/fleet.go`, `fleet_mcp.go`, `agent-plugin/beagleterm/skills/beagleterm-fleet` |

## One owner: the inventory's hub, else the daemon beside the window

The lease table must be ONE table that every host's agents see, and daemons never talk to each
other: the window is the only thing that reaches every host. `FleetHome` decides which daemon owns
it:

- **The hub, when the inventory names one.** `machines.kdl` (`FLEET_MACHINES_FILE`, else
  `~/.config/fleet/machines.kdl`) marks the always-on agent hub `role "hub"`. The daemon on that
  machine — recognised by address, as `FleetInventory` does (`ssh -G`, a name lookup, or `local #true`)
  — owns the table **whether or not a window is attached to it**, and offers the inventory's
  `role "e2e"` machines as resources. Every other daemon, the window's own `--local` daemon included,
  owns nothing.
- **Otherwise the `--local` daemon**, the one the window starts, as before: a user with no fleet
  inventory keeps one table on their own computer.

The table used to live only beside the window. The agents were on the hub, a socket away from their
own daemon, but every `fleet lease`, renew and `fleet status` went out through the window — so when
the user's computer slept, or its window reconnected, every lease and every E2E run failed with
`no-window` (four times on 2026-12-12 alone).

A daemon that does not own the table proves the caller from its token, hands the request to one
window as `fleet.forwardRequested` (`WindowRequests`, as `desktop.forward` and `window.call` do), and
the window performs it on the **home** on that caller's behalf and answers `fleet.forwardResult`. The
window finds the home by asking each daemon it holds `fleet.home` (`{owner, declared, decided, hub, aggregates}`,
answered by every daemon without forwarding): a declared home wins, else the local daemon. A lease
relayed from the window's own local daemon is held as host `window-<computer>`.

Forwards come in three planes. The forwarding daemon sets `fleet.forwardRequested`'s `plane` through
`FleetRpcHandler.PlaneOf` for `lease` and `allocation`, and through `AskWindowAsync` for `host`: `lease` (lease, renew, release, status, resources) goes to the
home; `allocation` (allocation, reserve, unreserve, cancel, stats, overuseReply, startNow, prio) goes
to the **aggregator**, the daemon whose `fleet.home` says `aggregates: true` — the window's local
daemon; and `host` covers `fleet.hostRead` (see [fleet-allocation.md](fleet-allocation.md)).
When a hub is configured, the lease home and the allocation aggregator are different daemons. An
over-use reply goes to the aggregator that raised the incident. With no connected aggregator the forward fails
`unreachable`; a forward is never performed on the daemon it came from. The dock's lease list
and its release go to the home too, and the window subscribes to the home's `fleet.*` events.

Consequences, stated: a lease from a host that is not the home still needs an attached window
(`no-window` otherwise); the hub's own agents never do. A window whose computer has no inventory
still has a default table of its own for its local terminals, beside the hub's — deploy the
inventory there too to keep one table.

The Fleet panel's snapshot is aggregated by the window's local daemon, which does not own the table
while the hub does. After every lease event the window reads the home's `fleet.status` and hands it
to its local daemon as `fleet.leaseRows {hub, status}` (window only). That daemon uses the copy only
while it owns no table itself, maps the home's own `local` holders to the hub's name, and drops the
copy when the window that carried it disconnects, so the panel never shows rows nobody keeps
current. Releasing one goes to the home (`fleet:release`).

## Who holds a lease

A holder is a process its daemon PROVED, never a name:

- locally, the process the request's `callerToken` maps to (`CallerIdentity`);
- relayed, `onBehalfOf {host, processId, name}`, believed only from a connection that declared itself
  the window (`window: true`, refused to any connection that ever presented a token). The host is
  the bridge the window RECEIVED the request on (its `ConnectionKey`), never one the remote daemon
  names; `onBehalfOf` naming `local` is refused, since a local terminal proves itself.

## When a lease ends

The states of a lease are generated from the model that tests them: [lease](../states/lease.md). The races around them
have their own: [lease-takeover-race](../states/lease-takeover-race.md) (the owner restarts),
[lease-exit-race](../states/lease-exit-race.md) (the holder exits while it asks) and
[lease-waiter-race](../states/lease-waiter-race.md) (a waiter redials). In short, it ends when:

- its holder releases it (`fleet.release {leaseId}` or `{all: true}`);
- its holder's process goes: locally `ProcessRpcHandler.ProcessGone`; remotely the holder's daemon
  remembers what it forwarded for each process and forwards a release-all when it goes;
- nobody renews it within its TTL (default 2 min, 30 s - 12 h; swept every 15 s);
- the user releases it from the dock (`force: "user"`, only from a window, after a confirm).

- its waiter leaves: `bctl fleet lease` sends `whileConnected: true` with its request and its
  waiting renews, which ties a **queued** lease to that connection; when the connection closes (the
  command was killed) the lease expires `WaiterGoneGrace` (20 s) later unless a renew arrives from
  another connection (a redial). A daemon that forwards keeps the tie itself and forwards a release
  for the lease after the grace. An MCP `fleet_lease`, which leaves a lease queued on purpose, does not
  tie it.

Another agent's release is `not-yours`. Leases **are** kept across the owner's restart (a live upgrade
keeps every terminal; a remote holder is on another host): the owner writes them to
`fleet-leases.json` beside the resource list on every change (temp file, flushed, renamed) and reads
them back in their order, each with at least `RestoreGrace` (2 min) to be renewed. A holder that is
alive renews and keeps its machine or its place; one that is gone stops renewing and expires like
any other. Before, they were dropped, and every waiter had to ask again behind whoever asked first.
A lease that is still not found (`not-found`) is asked for again by name, as before. Resources are kept.

## Wire (daemon JSON-RPC, all `Unordered`)

| Method | Params | Result |
|---|---|---|
| `fleet.lease` | `target` (name or kind), `reason?`, `ttlMs?`, `whileConnected?` | `{lease}` |
| `fleet.renew` | `leaseId`, `ttlMs?`, `waitMs?` (≤ 25 s: long-poll while queued), `whileConnected?` | `{lease}` |
| `fleet.release` | `leaseId`, `all: true`, or `only: true` (releases the caller's single lease; refused with `data.reason: "ambiguous"` and `data.leases` if more than one); `force: "user"` from a window | `{released: [lease]}` |
| `fleet.status` | — | `{owner, resources: [{name, kind, capacity, held}], leases}` |
| `fleet.resources` / `fleet.addResource {name, kind, capacity?}` / `fleet.removeResource {name}` | | `{resources}` |
| `fleet.home` | — (never forwarded) | `{owner, declared, decided, hub, aggregates}` |
| `fleet.leaseRows` | `hub?`, `status` (the home's `fleet.status` reply); window only | `{used}` |
| `fleet.forwardResult` | `forwardId`, `ok`, `result?`, `reason?` (window → remote daemon) | `{settled}` |

A lease is `{id, target, resource, kind, state: held|queued, reason, holder: {host, processId, name},
requestedAt, grantedAt, expiresAt, position, mine}`. Errors carry `data.reason`: `bad-request`,
`no-identity`, `unknown`, `busy`, `not-found`, `not-yours`, `in-use`, `invalid`, `not-saved`,
`no-window`, `timeout`, `window-gone`, `unreachable`, `failed`.

Events (`fleet.queued`, `fleet.leased`, `fleet.released`) are in [events.md](events.md).
