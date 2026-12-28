# Performance profiling

Latency instrumentation for the three journeys a user actually feels, measured identically
across three transports (local, WSL, SSH workspace; Docker is not measured):

1. **Connection startup** — click connect → interactive session
2. **Typing** — keystroke → echoed character painted
3. **Command response** — submit → first output → complete

## Arming it

Two independent switches, both reaching the same gate:

```bash
# From process start — the only way to capture app/bridge startup itself.
BEAGLE_TRACE=perf dotnet run --project src/BeagleTerm/BeagleTerm.csproj \
  -p:SkipFrontend=true -- --dev-server --port 5280
```

```jsonc
// At runtime, against an already-running session — no restart, no lost warm state.
// Also resets the ring, so each arming starts a clean measurement window.
{ "type": "perf:enable", "payload": { "enabled": true } }
```

The frontend half mirrors the backend's `perf` category via the existing `config:trace`
handshake, and can also be driven directly through `window.__beaglePerf.setEnabled(true)`.

When disabled, every instrumentation site is a single volatile read plus a bitmask test.

## Reading it

| Message | Reply | Contents |
|---|---|---|
| `perf:snapshot` | `perf:snapshot:result` | aggregated stats per `(op, key)` |
| `perf:events` `{op, limit?}` | `perf:events:result` | raw samples; omit `op` to list op names |
| `perf:reset` | `perf:reset:result` | drops all samples |
| `perf:enable` `{enabled?}` | `perf:enable:result` | arm/disarm; omit `enabled` to follow the env var |

Every reply carries `enabled`. Check it — an unarmed run returns an empty `ops` array,
which is otherwise indistinguishable from "everything was fast".

In the browser: `window.__beaglePerf.snapshot()` / `.events(op)` / `.reset()`.

## Ops

Backend (`PerfTrace`), keyed as noted:

| Op | Key | Measures |
|---|---|---|
| `msg.parse` | message type | JSON parse + payload clone, on the transport read thread |
| `msg.dispatch` | — | parse **plus** the synchronous prefix of the handler (see below) |
| `msg.in` | message type | full handler duration |
| `msg.out` | message type | serialize + enqueue for an outbound frame |
| `rpc.write` / `rpc.wait` / `rpc.total` | RPC method | our write cost vs. time waiting on the peer |
| `rpc.writelock` / `rpc.socketwrite` | host | contention on the bridge's shared write lock |
| `bridge.parse` / `bridge.notify` | RPC method | inbound line parse; notification fan-out on the read loop |
| `connect.stage` | stage name | one bootstrap phase (`ssh:auth`, `wsl:probe`, `local:spawn`, …) |
| `connect.total` | connection key | whole connect |

Frontend (`window.__beaglePerf`):

| Op | Measures |
|---|---|
| `fe.msg.in` / `fe.msg.out` | handler fan-out / serialize, keyed by message type |
| `fe.pty.echo` | keystroke → echoed bytes received |
| `fe.pty.paint` | bytes received → xterm reports them painted |
| `fe.pty.batchDelay` | rAF coalescing delay in the output batcher |
| `fe.cmd.started` / `firstOutput` / `complete` | submit → ack / first output / done |

### `msg.dispatch` vs `msg.parse`

A large gap between these two is head-of-line blocking, and it is the highest-value signal
here. Handlers are invoked fire-and-forget, but **an async method runs on its caller's
thread until its first genuine `await`** — so a handler that does synchronous work, or
returns `Task.CompletedTask` after a blocking call, holds the transport *read* thread for
its whole duration. While it does, no further frontend message can even be read, so every
queued keystroke waits.

This is exactly how `getEnvironment` was found holding the read thread for 1.18s (a
sync-over-async bridge RPC behind `ISessionContext`'s synchronous surface). Handlers that
end in a blocking bridge call must be dispatched with `Task.Run` — or, better, made
genuinely async.

## The harness

`tests/playwright/tests/perf-connections.spec.ts` drives three transports (local, WSL, SSH)
through all three journeys and writes `tests/playwright/perf-report.txt` (readable table) and
`perf-report.json` (for diffing runs). Docker is skipped and listed as not measurable, because
`docker://` is a raw PTY with no session-server bridge.

```bash
cd tests/playwright
BASE_URL=http://127.0.0.1:5273 BACKEND_PORT=5280 BEAGLE_SKIP_SESSION_SERVER_BUILD=true \
  npx playwright test tests/perf-connections.spec.ts --headed
```

It is a measurement run, not a pass/fail gate: it asserts only that each transport became
interactive, so a slow result is reported rather than hidden behind a red test.

**`--headed` is required.** `requestAnimationFrame` does not fire in a hidden page, so the
PtyTerminal output batcher never flushes and echo numbers become meaningless.

Other traps:

- Start the frontend with `tman run --alias frontend` (which passes `--host 127.0.0.1`) and
  set `BASE_URL=http://127.0.0.1:5273`; `[::1]` does not connect against it. A bare
  `pnpm dev` binds IPv6 only (`[::1]`).
- The backend's own WebSocket is `ws://127.0.0.1:5280` with **no `/ws` path** (that path
  exists only on the Vite proxy), and `localhost` resolves to `::1`, which it doesn't bind.
- A warm local daemon means no `connect.stage` rows for `local` — it reattached instead of
  spawning. Stop it (`--stop-local` on the SessionServer binary) to measure cold start.
- Empty columns are annotated with why. An unannotated empty column is a harness bug, not
  a zero.
