# Fleet leases

Agents share some machines: two runs of the Windows E2E suite on one box break each other. A
**lease** is a turn on such a machine. Linux build runners are booked by `fleet-run`, not here.
What every machine's tman runs, and the agent slots BeagleTerm takes, are in
[fleet-allocation.md](fleet-allocation.md); a lease is one kind of allocation there.

| Piece | Where |
|---|---|
| Lease table (FIFO, name or kind, capacity, TTL) | `src/BeagleTerm.SessionServer/Fleet/FleetLeaseTable.cs` |
| `fleet.*` RPCs, identity, forwarding | `src/BeagleTerm.SessionServer/Fleet/FleetRpcHandler.cs` |
| Resource list on disk | `FleetResourceFile`, at `BeagleTermPaths.FleetResourcesPath` (`<data dir>/fleet-resources.json`, per instance) |
| Window relay of a remote daemon's request | `src/BeagleTerm/App/Handlers/DaemonDesktopBackend.Fleet.cs` |
| Dock section | `FleetMessageHandler` (`fleet:status`, `fleet:release`), `stores/fleet-leases.svelte.ts`, `DockSidebar.svelte` |
| CLI, MCP tools, skill | `tools/beaglectl/fleet.go`, `fleet_mcp.go`, `agent-plugin/beagleterm/skills/beagleterm-fleet` |

## One owner: the daemon beside the window

The lease table must be ONE table that every host's agents see, and daemons never talk to each
other: the window is the only thing that reaches every host. So the table lives in the **local**
session server (the `--local` daemon the window starts). A WSL/SSH daemon has no table: it proves
the caller from its token, hands the request to one window as `fleet.forwardRequested`
(`WindowRequests`, as `desktop.forward` and `window.call` do), and the window performs it on the
local daemon on that caller's behalf and answers `fleet.forwardResult`.

Consequences, stated: a remote lease needs an attached window (`no-window` otherwise); two windows
on two computers are two tables; the `fleet.*` events appear on the local daemon's stream only.

## Who holds a lease

A holder is a process its daemon PROVED, never a name:

- locally, the process the request's `callerToken` maps to (`CallerIdentity`);
- relayed, `onBehalfOf {host, processId, name}`, believed only from a connection that declared itself
  the window (`window: true`, refused to any connection that ever presented a token). The host is
  the bridge the window RECEIVED the request on (its `ConnectionKey`), never one the remote daemon
  names; `onBehalfOf` naming `local` is refused, since a local terminal proves itself.

## When a lease ends

- its holder releases it (`fleet.release {leaseId}` or `{all: true}`);
- its holder's process goes: locally `ProcessRpcHandler.ProcessGone`; remotely the holder's daemon
  remembers what it forwarded for each process and forwards a release-all when it goes;
- nobody renews it within its TTL (default 2 min, 30 s - 12 h; swept every 15 s);
- the user releases it from the dock (`force: "user"`, only from a window, after a confirm).

Another agent's release is `not-yours`. Leases are **not** kept across a daemon restart: local
holders die with the daemon that owns their terminals, and a remote holder's next renew answers
`not-found` — `beaglectl fleet lease -- cmd` then asks for the same machine by name and says so.
Resources are kept.

## Wire (daemon JSON-RPC, all `Unordered`)

| Method | Params | Result |
|---|---|---|
| `fleet.lease` | `target` (name or kind), `reason?`, `ttlMs?` | `{lease}` |
| `fleet.renew` | `leaseId`, `ttlMs?`, `waitMs?` (≤ 25 s: long-poll while queued) | `{lease}` |
| `fleet.release` | `leaseId` or `all: true`; `force: "user"` from a window | `{released: [lease]}` |
| `fleet.status` | — | `{owner, resources: [{name, kind, capacity, held}], leases}` |
| `fleet.resources` / `fleet.addResource {name, kind, capacity?}` / `fleet.removeResource {name}` | | `{resources}` |
| `fleet.forwardResult` | `forwardId`, `ok`, `result?`, `reason?` (window → remote daemon) | `{settled}` |

A lease is `{id, target, resource, kind, state: held|queued, reason, holder: {host, processId, name},
requestedAt, grantedAt, expiresAt, position, mine}`. Errors carry `data.reason`: `bad-request`,
`no-identity`, `unknown`, `busy`, `not-found`, `not-yours`, `in-use`, `invalid`, `not-saved`,
`no-window`, `timeout`, `window-gone`, `unreachable`, `failed`.

Events (`fleet.queued`, `fleet.leased`, `fleet.released`) are in [events.md](events.md).
