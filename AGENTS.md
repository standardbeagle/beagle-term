# BeagleTerm

Photino.NET desktop terminal. Svelte 5 frontend (`src/BeagleTerm.Frontend`), .NET backend
(`src/BeagleTerm`), PowerShell SDK, and a session server (`src/BeagleTerm.SessionServer`)
that runs locally or on a WSL/SSH host.

**Words.** Use the words of [docs/domain-dictionary.md](docs/domain-dictionary.md) in code, texts, tests and commits, and add a
new concept there in the change that brings it.

**This is the short version.** The full text is in `.claude/rules/guide/`, one file per topic, listed
under [Read before you change](#read-before-you-change). "→ `name`" means `.claude/rules/guide/name.md`.

## Commands

**Run these through `tman` (`.tman.kdl`), not raw.** Every tman invocation sweeps
orphans, which is what stops stray SessionServer daemons and `dotnet watch` hosts from
accumulating — the cause of the recurring MSB3021/MSB3027 build-lock failures and of
port-5280 collisions. Raw `dotnet test` / `pnpm dev` skip that sweep.

```bash
tman gate                  # THE per-change gate: ~4000 tests, ~55-65s of test phase + build
tman build                 # supervised solution build
tman build-e2e             # only what E2E runs (backend + payloads; web host when a spec needs it)
tman check                 # svelte-check, then the browser tests' types   tman vitest   # frontend unit tests
tman models                # the daemon's state models (Linux/WSL, on a runner); part of a full test run, and in CI (models.yml)
tman ls                    # what is running       tman clean    # reap orphans

# Dev servers — always named singletons, so a restart replaces rather than races :5280
tman run --name backend  --replace --alias backend    # :5280
tman run --name frontend --replace --alias frontend   # :5273 (binds IPv4 on purpose)

# E2E (needs the dev servers up)
tman fixtures                              # Docker SSH auth-matrix + PTY fixtures
tman run --name backend --replace --alias backend-e2e   # backend + SSH fixture aliases
tman e2e-distro                            # once per machine: the dedicated WSL distro (beagle-e2e)
tman e2e                                   # full suite: supervised, batched, journaled
tman e2e resume | status | detach          # carry on a stopped run / read its journal / run it detached
tman e2e1 tests/pty.spec.ts                # one spec (args forwarded to playwright; no --)

tman affected -Since origin/main               # THE command before a push: unit tests that mention what changed, the rules over
                                               # the whole tree (hygiene, lints), and what of the pull request it did not run
tman affected                                  # the edit-run loop: the same for uncommitted changes, else the last commit
                                               # (-List, or files)
tman timings                                   # where test time went: slowest groups/tests/specs of the last runs
tman testf "FullyQualifiedName~FileTree"       # focused unit filter (no --)
tman unlock                                    # free Debug DLL locks
tman stop-daemon                               # stop the persistent local SessionServer

# Windows desktop app
tman publish-win           # -> publish/win-x64 (clean, embed servers, verify)
tman install-win           # -> %USERPROFILE%\.local\opt\beagle-term + Start Menu
tman verify-package        # audit a package directory
```

- `backend-e2e`, not `backend`, for SSH E2E; the full suite restarts the backend between batches; exit 2
  means the run was stopped, not that a test failed. From an agent, use `tman e2e detach`. → `running-e2e`
- Failures are kept in `test-results/failures.jsonl`. The fast gate excludes whole
  namespaces: run the specific filter too and confirm a nonzero count. → `dotnet-tests`
- The frontend must bind IPv4; the dev backend needs its per-launch token. → `running-e2e`
- The CLI is `bctl`; `beaglectl` is a shim for its old name. → `agent-plugin-and-bctl`

## CI

- Pull requests merge in batches. Label one `merge-ready` once its own checks (frontend, lints, models,
  installers) are green, `hygiene` is green on its latest commit, and it is reviewed. **Never merge by
  hand.** On a pull request the required `test` stays pending: the slow jobs run on the batch only.
- Keep a stack in draft until it is meant to merge: a draft runs the GitHub-hosted lints only.
- To run the slow jobs on a branch before that, for Windows code say:
  `gh workflow run dotnet-tests.yml --ref <branch>`.
- A test that starts reading a frontend or spec file needs a `read` line in
  `scripts/ci/dotnet-suite-reads.txt`; a new check goes in a workflow `merge-batch.yml` calls.

→ `ci-and-merging`

## Never

- **Tests never construct `SessionStore()`, `SessionRegistry()`, `SessionServer()` or
  `ServiceContainer(sm)` without a store**: each opens the developer's real files and migrates them. Use
  `TempStore.Create()` and `SessionServer.CreateIsolatedForTests()`. → `dotnet-tests`
- **Never make a failed reattach delete state.** Could not verify is not the same as dead. → `restart-and-restore`
- **A client disconnect releases a session, never closes it.** Closing a desktop detaches it; only
  shutting it down ends its work, and a stop ends only what its caller names. → `agent-chats`,
  `desktop-shutdown`
- **Nothing deletes a transcript by age or size**, and a failed transcript read is not evidence that no
  transcript exists. → `transcripts`
- **Never declare a live deployer dead**: a deploy lock whose holder is uncertain waits and ages out. →
  `deploy-to-hosts`
- **Instance isolation is both halves or neither**: database and socket namespace, locally and on every
  remote host. Never spell `.beagle-term` in a host script, and never compute an app location outside
  `BeagleTermPaths`. → `instances-and-paths`
- **A `pkill -f` pattern must not match its own `sh -c`, nor another instance's daemon.** →
  `writing-e2e-specs`
- **Never set `BEAGLE_AUTO_REPLACE_SERVER` for a real user**; it is the headless auto-approve. →
  `running-e2e`
- **No private infrastructure names in the tree**: this repository is public. Use the aliases
  (`basehub`, `basebox`, `buildhostN`, `100.64.0.x`, `/home/dev`). → `security`

## Security requirements

These are load-bearing, not style. The daemon runs with the connecting user's uid and is
reachable over SSH-forwarded sockets, so an authenticated client is the threat model.

The short form, numbered as in the full text. → `security`

1. **Contain paths at capability boundaries.** Copy the shape of `GitRpcHandler.ResolveContainedChild` +
   `EnsureHandleRemainsContained` for any new file-touching capability.
   `FileRpcHandler.ResolveRemotePath` is not containment.
2. **Validate bounds before allocating.** Whole-file reads and writes cap at
   `FileRpcHandler.MaxFileBytes`, wire frames at `MaxFrameChars`. A download has no size cap: it reads
   slices.
3. **Never leak internals in errors.** Reply with an allowlisted message via `ReplyError`, never
   `ex.Message`, and echo the request's ids (`RequestIds.From(payload)`).
4. **Never touch user/system SSH files.** Test fixtures write only to `tests/playwright/.ssh-test-state/`.
5. **A project referenced by the SessionServer must declare its RIDs**, the same list in all of them. A
   diff deleting `net10.0/<rid>` lockfile sections means a `RuntimeIdentifiers` line has gone missing. Do
   not restore with `-r <rid>`.
6. **A caller is who its token proves, never who it says it is.** Never log, print or echo a token or
   `mcpServers` values. Output and screen text leave the daemon only through the redaction. Force is not
   a bypass of the user.

Verify: `pwsh scripts/verify-current-source-security.ps1` (clean NuGet root, lockfile
snapshots, runs the Git/process-runner security suites).

## Architecture

**Session server is the source of truth** (tmux model). It owns PTY sessions, AI chat,
desktop layout, and execution history; they survive GUI death and reconnects. The GUI is a
thin attach/detach client that owns no critical state. Remote `/commands` use remote
resources — `/claude` on a WSL workspace runs the CLI on that WSL host.

**The bridge is the lifetime boundary.** Whatever runs in a session server outlives the GUI;
whatever runs in the GUI dies with it. So `ConnectionKey != "local"` is not a style violation,
it is a lifetime switch — it is what made a local `/acp` die on reload while the identical WSL
one lived. `AcpMessageHandler.ResolveChannel` takes the bridge whenever the session has a context;
`LocalAcpChannel` in the GUI is the no-bridge fallback, not the local path.

**Capability plane.** Features that read files or run processes belong here, not in the GUI.
Recipe: DTO in `BeagleTerm.Capabilities` → handler in `SessionServer/Capabilities/` (owns run
*and* parse) → thin proxy in `BeagleTerm/Capabilities/` → renderer. **Zero transport edits.**
Handlers/proxies never name `LocalSessionBridge`/`WslConnection`/`WorkspaceConnection`, and
feature code never branches on `IsRemote`/`IsLocal`. Enforced by
`CapabilityBoundaryInvariantTests` in the fast gate: it fails on the three transport type names
and on `IsRemote`/`IsLocal`/`ConnectionKey` used as a condition, with comments stripped first
(a DTO *property* named `IsRemote` is allowed; branching on one is not).

- **A restart is not an exit.** The daemon holds every live thing in memory; what survives it is the
  record (`desktops.db`, transcripts). → `restart-and-restore`, `transcripts`
- **Every decision has one owner.** Ask a transport question of the config, the route or the manager
  interface; never branch on transport kind in a second place. → `transports`
- **`ServerDeployment.IsDotNetCompatible` is the sole judge** of the two server payloads, FD and SC. →
  `deploy-to-hosts`
- **The daemon has the screen.** A terminal that missed bytes is repainted from it; a new way to lose
  output gets a trigger there, never its own repair. → `terminal-screen`
- **Deadlines are on silence, not duration.** An RPC that touches per-client mutable state must declare an
  ordering key (`DispatchOrdering.KeyFor`); a stateless one returns null. The frontend asks through
  `lib/stores/rpc.ts`. No disk I/O on a hot path or under a lock other work needs. →
  `requests-and-messages`
- **The runspace runs one pipeline**, so every read takes its gate (`WithRunspace`). `PSHOME` is set
  before any SDK call; no `PublishSingleFile`. → `powershell`

## Read before you change

Open the file before you edit, and again after a context compaction. Codex, opencode, Antigravity and
Copilot find the parts only through this list. Claude Code also loads one by itself when it opens a file
matching its `paths:`, but not for a command or a plan. All in `.claude/rules/guide/`:

- `running-e2e` — run E2E, read its result, or change `scripts/*e2e*`, `scripts/start-*`, fixtures setup, the dev token
- `writing-e2e-specs` — write or change a Playwright spec: the `// e2e:` first line, remote readiness, `pkill` and the daemon's process name
- `dotnet-tests` — write or run .NET tests or state models: real databases, temp files, hangs, time limits, gate filters and speed
- `frontend-build-and-tests` — change vitest or Vite config, lazy imports, or a unit test near the terminal
- `packaging` — change a publish, install, push or package script, or a `.csproj`
- `instances-and-paths` — touch an app location, socket path, instance name, log location or `paths.conf`
- `agent-plugin-and-bctl` — change `tools/bctl`, agent skills, Program Question / Edit, or the Claude renderer setting
- `ci-and-merging` — label a pull request, or change a workflow, `scripts/ci` or test shards
- `agent-chats` — change `/acp`, `/claude`, Copilot records, permission levels, the reviewer, or chat restore
- `hub-guard` — change how agents' build and test steps are judged on a hub
- `transports` — change SSH/WSL connections, routing, reconnect, connection keys or host names
- `deploy-to-hosts` — change deploy, the deploy lock, host preflight, PowerShell remoting, live upgrade or replacing a server
- `terminal-screen` — change PTY output, the emulator, repaint, images, read-only terminals, signals or working directory
- `restart-and-restore` — change restore, reattach, interruptions, resume records or tile starts
- `transcripts` — change what is recorded, replayed or deleted
- `requests-and-messages` — add or change an RPC, a message, a deadline, a cancel, ids, WebSocket sends or a store write
- `desktop-shutdown` — change closing, shutdown, stop rules or host proof
- `desktop-layout` — change desktops, tabs, attachments, docks, sync between windows or `desktop.resolve`
- `activity-state` — change working / stalled / needs-input, status records or attention
- `posts-and-answers` — change notices, questions, surfaces, answers, mailbox delivery or the post column
- `projects` — change the projects list or run lines
- `widget-panels` — change a git or widget panel, its binding, or Disconnect / Close
- `file-transfers` — change drag-and-drop upload or transfers
- `powershell` — change the runspace, warm-up, completion, prompts, PowerShell logging or bash transpile
- `security` — add anything that touches files, sizes, errors, SSH files, RIDs or lockfiles, tokens, force or names
- `gui-process` — change GUI startup, the hidden console, Photino logging or the debug log

## Rules

Non-obvious invariants live in `.claude/rules/`. Read the one that matches before editing:
`tmux-architecture`, `session-bridge-first`, `capability` boundary (see above),
`deployment-topology`, `event-subscriptions` (bare `+=` on singletons is CI-blocked),
`flush-sync` (`$state` mutated in a WebSocket `on()` needs `flushSync`), `correlation-ids`
(never match on a null sessionId), `single-source-of-truth`, `no-dom-state`,
`uniform-pty-behavior`, `message-naming` (`domain:action`), `e2e-test-requirements`,
`test-multi-desktop`, `port-configuration`, `god-objects`, `cleanup-on-destroy`,
`svelte-component-patterns`, `test-hygiene` (env vars / timing upper bounds / unbounded waits /
connection singletons need a serial collection or a bound — gated, with a shrink-only allowlist).
`fleet-is-a-plugin`: fleet is moving out of core into a plugin, so core must not grow it. The
design and plan are in `docs/design/plugin-architecture.md`. `CoreFleetBoundaryInvariantTests` (fast
gate) enforces it with a shrink-only allowlist, `tools/lint/core-fleet-allowlist.txt`. When core
needs a fleet hook, build the generic extension point instead.

Text for people formats dates and numbers through `formats.svelte.ts`, `ViewerFormats.cs` or
`formats.go`; wire, storage and logs stay ISO 8601 UTC.

## Gotchas

- Running app/daemon lock Debug DLLs (MSB3021/27) → `tman unlock`. Routing work through
  tman in the first place prevents the accumulation that causes this.
- Restarting the dev server does **not** reload the session server → `tman stop-daemon`. → `deploy-to-hosts`
- No unit test may import `@xterm/xterm`; a timer one test file leaves pending fires during the next. →
  `frontend-build-and-tests`
- The GUI's debug log is per instance; grep it for `[UiProbe]` before guessing at "Not Responding". →
  `gui-process`
