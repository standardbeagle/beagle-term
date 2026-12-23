# BeagleTerm

Photino.NET desktop terminal. Svelte 5 frontend (`src/BeagleTerm.Frontend`), .NET backend
(`src/BeagleTerm`), PowerShell SDK, and a session server (`src/BeagleTerm.SessionServer`)
that runs locally or on a WSL/SSH host.

## Commands

**Run these through `tman` (`.tman.kdl`), not raw.** Every tman invocation sweeps
orphans, which is what stops stray SessionServer daemons and `dotnet watch` hosts from
accumulating — the cause of the recurring MSB3021/MSB3027 build-lock failures and of
port-5280 collisions. Raw `dotnet test` / `pnpm dev` skip that sweep.

```bash
tman gate                  # THE per-change gate: ~4000 tests, ~55-65s of test phase + build
tman build                 # supervised solution build
tman build-e2e             # only what E2E runs (backend + payloads; web host when a spec needs it)
tman check                 # svelte-check          tman vitest   # frontend unit tests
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

# Opt-in chaos scenarios in tests/connect-restore-robustness.spec.ts (each kills or fails
# something every sibling spec depends on, so run them ALONE):
#   BEAGLE_E2E_DAEMON_RESTART=1 tman e2e1 tests/connect-restore-robustness.spec.ts -g "daemon restart"
#   start the backend with BEAGLE_E2E_FAIL_RESTORE=3 (fails the first 3 desktop:restore
#   requests, then recovers), then BEAGLE_E2E_FAIL_RESTORE=3 tman e2e1 ... -g "failed desktop:restore"
# Opt-in benchmark (skipped otherwise; ~4.5 min, a measurement rather than a gate):
#   BEAGLE_E2E_PERF=1 tman e2e1 tests/perf-pty-throughput.spec.ts --headed

# A full run can be split across machines: each runs one shard of the spec list. With a
# per-spec duration table at tests/playwright/e2e-durations.json (not checked in; build it from
# your own journals) shards are weighed by it, greedy longest-first, so every machine computes the
# same split; without one every spec weighs the same.
#   BEAGLE_E2E_SHARD=1/2 tman e2e        # this machine's half
#   pwsh scripts/update-e2e-durations.ps1 test-results/e2e   # build the table from journals
#   pwsh scripts/run-e2e.ps1 shard-plan 2                    # print the split, run nothing
# BEAGLE_FRONTEND_PORT=5274 moves a run's frontend off 5273 (alias, runner and backend origin check
# all read it) when another checkout's dev server holds 5273.

tman affected                                  # the edit-run loop: unit tests that mention what changed
                                               # (uncommitted, else last commit; -Since <ref>, -List, or files)
tman timings                                   # where test time went: slowest groups/tests/specs of the last runs
tman testf "FullyQualifiedName~FileTree"       # focused unit filter (no --)
tman unlock                                    # free Debug DLL locks
tman stop-daemon                               # stop the persistent local SessionServer

# Windows desktop app
tman publish-win           # -> publish/win-x64 (clean, embed servers, verify)
tman install-win           # -> %USERPROFILE%\.local\opt\beagle-term + Start Menu
tman verify-package        # audit a package directory
```
**The full suite restarts the backend between batches, because it has to.** The dev backend
degrades as a run proceeds — runspaces accumulate until session construction stops working, while
`/health` still answers 200. Past ~70 tests that produces failures with nothing to do with the
code: one run ended with `smoke`, `theme` and `viewer` failing at 1-2ms each, all of which pass on
a fresh backend. A credential prompt left pending by an earlier spec leaks the same way and fails
the next one with an "Authentication required" dialog intercepting a click.

`tman e2e` therefore runs the specs in batches (`BEAGLE_E2E_BATCH`, default 8) and restarts the
backend between every one. Gating that on `/health/session-capacity` was tried and did not work:
across the first three batches of a real run, wall time grew 3.9min -> 7.5min -> 9.6min while
`status` stayed `ok` and the session count stayed well under any sane cap — and specs had already
begun failing in 1.2-1.4s with "wsl session manager was not available". The endpoint reports
liveness, not capacity to do more work. A restart costs ~20-30s against batches measured in
minutes, so paying it every time is cheaper than guessing.

The root cause has since been fixed: `closeAllSessions` left every test's daemon-side session
manager alive (the bridge client belongs to the backend process, so the abandonment sweep never
saw them as disconnected), and it now sends `sm.disconnect` for each before clearing state; the
GUI-side companion leaks on reload and tile-kill are closed too, and `health` now reports
`sessionManagers` / `detachedSessionManagers` counts so a runaway is a number, not a mystery.
Batching remains the default until a full unbatched run confirms the accumulation is gone —
check the counts across a run before removing it.

The restart happens BETWEEN playwright processes, never inside one: many specs hold a
worker-scoped page with a live remote session in `beforeAll`, so restarting under them would
break tests for the very reason this exists to prevent.

A corollary for reading results: a test that fails in **0-2ms** did not run. That is a failed
`beforeAll`, and it has two unrelated causes that look identical — cold Docker fixtures at the
start of a run, or an exhausted backend late in one.

**A full run has an owner, and a stop is not a failure.** The suite is an hour or more across
five process trees — frontend, backend, the local daemon, playwright's browsers, and a WSL VM
holding eight SSH containers — and on Windows nothing ties them together: a kill does not
propagate down a tree, and a server whose runner died is an orphan the next `tman` call reaps.
Every item below ended a run that reported it as test failures, or as nothing at all:
the 30m alias cap was shorter than the suite; a backend that did not come back after a
between-batch restart was ignored (`| Out-Null`) and the next batch failed every test in 0-2ms;
the Docker fixture setup re-ran in every playwright process, ten times a run; the machine ran
out of memory mid-batch and the run was killed by whatever launched it; the frontend, an orphan,
was reaped mid-batch and the rest of the run skipped on `ERR_CONNECTION_REFUSED`.

`scripts/run-e2e.ps1` now does four things about that. It **preflights every batch**: free
memory above a floor (`BEAGLE_E2E_MIN_FREE_GB`, 5 — it waits up to `BEAGLE_E2E_MEM_WAIT_MIN`,
then stops and names the largest processes), frontend up and current (started under its tman
name if down, restarted if it started before the newest file under `src/` — a long-lived Vite
serves a spec's `import('/src/lib/stores/…')` a different module instance than the page's after
a store edit, which failed the same two specs on every run; another checkout's server on :5273
stops the run instead), backend restarted and healthy. Targeted runs (`e2e1`) get the same
frontend check, and replace a backend that is down or is the plain dev one with `backend-e2e`:
the dev backend answers `/health` identically but has no mock agents, so the agent-chat specs
reached a real agent and timed out on its answer. It sets the fixtures up **once**, before batch 1, and a setup
failure stops the run instead of surfacing as skips. It **journals** each batch as it finishes
under `test-results/e2e/<runId>/` (`run.json`, `batches.jsonl`, the playwright JSON report of
every failing batch, and its page snapshots in `batch-<n>-artifacts/` — the next playwright
process empties its own output dir) and appends failed tests to `test-results/e2e/failures.jsonl`, so
`tman e2e status` can say what a killed run did and `tman e2e resume` can carry it on. And it
separates **stopped** from **failed**: exit 2 means the infrastructure ended the run and no
verdict was reached; a failing batch that ends with a server down is recorded as void and run
again, never counted. `tman e2e detach` starts the run under its own tman name so its lifetime
is not its launcher's — from an agent, use that rather than a backgrounded shell.
`BEAGLE_E2E_SPECS='wsl-*,stale-*'` runs a supervised subset; `BEAGLE_E2E_TIER=windows|linux` keeps only that tier of `tests/playwright/e2e-platforms.json`.

**Every spec says where it runs: `tests/playwright/e2e-platforms.json`.** `linux` specs (platform-neutral UI
and daemon behaviour, and the SSH/Docker specs, whose fixtures are Linux containers) run per change on the
Linux fleet runners; `windows: <why>` specs (WSL, ConPTY, a `win32` branch, the local Windows shell) run on the
Windows E2E boxes, which can run everything and do nightly. Off Windows, `tman e2e` hands over to
`scripts/run-e2e-linux.ps1`, which runs only the linux tier, on its own ports and app directories, one stack
per machine. Give a new spec an entry. One without an entry runs on Windows only, and Fast Checks
(`node tests/playwright/scripts/check-e2e-platforms.mjs`) warns about it and about an entry whose spec is
gone. It fails a malformed value or a `linux` spec that drives WSL. The first two used to fail, which turned
main red after merges (#309, #320): a PR whose checks ran on an older base was green, then red beside the next.
dev-setup's `bt-e2e --where auto` splits a run by this file.
**A green run whose fixtures were not up is not a full verdict.** When Docker does not answer in WSL the SSH and
Docker-PTY specs skip, and the run can still exit 0: that was 134 of 148 runs on the Windows E2E boxes in one week
(2026-12-05..12). `run.json` records `fixtures`, and the run's last line says `FIXTURES <state>` unless they were
up; report such a run as "SSH/Docker specs not run". Fixtures are therefore **required by default**: a run whose
specs need them (any spec naming `checkSshFixture`, `checkDockerFixture`, `checkNoDotnetFixture`, `beagle-test-ssh`
or `docker://` — a full run always does) stops with exit 2 and a message saying why when `wsl.exe docker info` does
not answer, when fixture setup fails, or when `BEAGLE_SKIP_FIXTURE_SETUP=true` and they are not up.
`BEAGLE_E2E_REQUIRE_FIXTURES=0` is the opt-out for a local run on a machine without Docker in WSL (the specs skip and
the FIXTURES line says so); `=1` requires them even for a subset that does not need them. What took the Windows
E2E boxes' fixtures down was WSL, not Docker: those boxes have no interactive logon and are reached over a de-elevated
ssh token, and a WSL VM started that way gave non-elevated launches no C: (drvfs) mount — first every non-elevated
`wsl.exe` timed out (`Wsl/Service/0x8007274c`, the VM's `dmesg` saying `Non-Admin namespace has not been initialized`),
then, after a WSL restart, launches worked but `wslpath` could not reach the checkout — while elevated launches kept
`/mnt/c` and Docker throughout. The box runner therefore runs the box script elevated. Diagnose with
`grep ' /mnt/c ' /proc/self/mounts` from a plain `wsl.exe`, not from an ssh session into the VM.

**A backend killed mid-deploy leaves the host's deploy lock held for five minutes.** The lock
(`~/.beagle-term[-<instance>].deploy.lock` — per instance, so E2E's is `~/.beagle-term-e2e.deploy.lock`;
`RemoteConnectionBase.AcquireDeployLockScript`) is released by the
deployer's own `finally`, and a kill runs none; it then ages out after `DeployLockStaleSeconds`
(300). Until it does, a connect to that host fails with *"Another deploy is in progress ... no
session server is running yet"* — or, when a daemon is up, attaches WITHOUT the deploy it needed,
which is how `sc-deployment`'s "version file is written" read `stale-hash` for a reason that had
nothing to do with deployment. The runner produced this itself: fixture setup restarts the SSH
containers under the previous backend, whose reconnect loop starts a deploy, and the batch restart
ends that backend seconds later. `run-e2e.ps1` therefore clears the e2e instance's lock on the hosts
it owns (the fixture containers and the dedicated distro, never a default one) after every backend
restart. Diagnose with `ls -la --time-style=+%s ~/.beagle-term-e2e.deploy.lock` on the host: a lock
older than the backend that is running is an orphan.

**The deploy lock answers to an owner** (`DeployLockOwner`, `RemoteConnectionBase.TakeDeployLockAsync`
— one skeleton for both transports, which each had their own copy). The lock's `owner` file holds
`token=… machine=… pid=… start=…`, and that buys two things the bare directory could not. Release
is compare-and-remove (`RemoveDeployLockScript(token)`): it used to be an unconditional `rm -rf`,
so a holder stolen from after the stale timeout deleted its successor's lock, and a connect
cancelled after the host had made the directory — acquire ran outside the caller's `try/finally` —
leaked it for the full five minutes. And a contended acquire now learns WHO holds the lock before
waiting: the first attempt does not wait and prints the holder, and a holder that is a process of
THIS machine (same machine id, pid gone or reused — start time compared) is released by its own
token at once. That is the force-quit-and-relaunch case, which used to be five minutes of *"Another
deploy is in progress"*. Everything uncertain still waits and ages out as before: another machine's
deployer, an owner an older build wrote (no token), a host with no stable machine id. Never widen
that — declaring a live deployer dead is the corruption the lock exists to prevent. The runner
still clears the lock on the hosts it owns: it is cheap, and it covers a lock left by a build from
before the owner file carried a token.

**The WSL specs drive a dedicated distro, `beagle-e2e`.** They used to run against the machine's
default distro — a developer's working one — and four of them reset the host by killing every
session daemon in it (`wsl-bootstrap`, the WSL half of `stale-binary-upgrade`, one test each in
`connections` and `wsl-pty`), so they were held back by hand and the cold-bootstrap and redeploy
paths went unexercised on most runs. `tman e2e-distro` (`scripts/setup-e2e-wsl-distro.ps1`)
builds the distro from `docker export ubuntu:24.04`, provisions pwsh and the .NET **SDK** (the
deploy probe is `dotnet --version`, which a runtime-only install cannot answer, so without the
SDK every connect silently takes the SC path), and proves its daemon socket directory is not
visible from any other running distro. `run-e2e.ps1` sets `BEAGLE_E2E_WSL_DISTRO` when the
distro exists; `getDefaultWslDistro()` and every `wsl` probe honour it (`wslCommand()` — a bare
`wsl <cmd>` runs in the default distro no matter what the spec connects to). The four are
tagged `@destructive` and guarded by `destructiveWslAllowed()`, in `beforeAll` too, since
that is where two of them do their killing: without the dedicated distro they **skip with a
reason**, and `BEAGLE_E2E_DESTRUCTIVE=1` is the deliberate override. Docker stays in the default
distro; `BEAGLE_E2E_WSL_DISTRO=default` opts a run back onto it.

**A remote session is not ready when the textarea first says "Enter command".** With
`?auto-session=wsl://…` the restored Desktop 1 comes up on its LOCAL session first and the remote
connect rebinds the process when it lands (measured: local ready at +0.5s, WSL bound at +13s). A
command typed in that window runs on the local shell, its completion is dropped by the rebind,
and the desktop sits at "Running..." until the test times out — which reads as "ls hangs on WSL".
`waitForSession` / `addDesktop` therefore wait for the tab's connection badge (`.connection-badge`,
absent for a local session) before accepting the placeholder, and widen the running test or hook
to the cold-connect budget for remote URIs (a first connect after a rebuild deploys the payload and
cold-starts the daemon; 30s default hook timeouts failed the first WSL spec of every run).

**A `pkill -f` pattern must not match its own `sh -c`.** The daemon-reset in the deployment specs
was `pkill -f workspace-server.--daemon; pkill -f SessionServer.dll.--daemon`: the first pattern
matched the wrapper shell whose command line contained it, killed the shell, and the second pkill
never ran — the daemon survived, no redeploy happened, and the "version file is written" tests
read MISSING for a reason that had nothing to do with deployment. Use the bracket form
(`'[S]essionServer.dll --daemon'`), which the literal `[S]` in the shell's cmdline does not match;
`WslConnection` does this for the same reason, and scopes it to ONE instance by matching the
install directory (`'[.]beagle-term-dev/workspace-server --daemon'`, `RemoteHostLayout.KillOrphanDaemonsScript`)
— a bare `[w]orkspace-server` pattern stopped every instance's daemon on the host. The version marker is the LAST thing the
deploy chain writes and a connect can be answered from the shared session manager's reconnect
while the deploy still runs beside it, so those tests poll for the marker rather than read it once.

**On Linux the daemon's process name is `beagle-sessiond`, and the `--attach` relay's is `beagle-attach`**
(`ProcessTitle`, `prctl(PR_SET_NAME)` on the main thread at each mode's start, before its first await). The executable's
name was `dotnet` for the FD payload, and that is the name a build host's earlyoom `--prefer`s: on
2026-12-11 it was killed with the builds, and every terminal it held went with it. Only `comm` changes.
The command line and `/proc/<pid>/exe` are the same, so every `pkill -f` / `pgrep -f` above still
matches. A matcher on the name (`pkill dotnet`, `pgrep -x workspace-server`) no longer finds the
daemon, and nothing may be written that way. A SIGTERM is logged to `server.log` with the host's
memory at that moment, and boot logs `oom_score_adj`. The adj is inherited (0 under SSH), and an
unprivileged daemon cannot lower it.

**A published app needs `BeagleTerm.SessionServer.dll` next to its binary.**
`LocalSessionBridge.FindServerBinary()` probes `AppContext.BaseDirectory`; its other probe
is a dev-tree path that does not exist in an install, and the "falling back to in-process"
branch does NOT yield a working bridge — every local session fails with *"Local SessionServer
bridge is not available"* while the window still opens. `scripts/build.sh` and
`scripts/publish-windows.ps1` both publish the local server into each app dir, and
`scripts/verify-package.ps1` fails the build if it is absent. The
`session-server/<rid>{,-fd}` directories are a different thing — payloads pushed to
WSL/SSH hosts, not the local daemon.

**`tman push-win` is built to be quick, and stays honest about freshness.** `scripts/build.sh` runs
the frontend, both session-server payloads and the app side by side, and `push-windows.sh` turns on a
build cache (`scripts/deploy-cache.sh`, `~/.cache/beagle-build`, `BEAGLE_BUILD_CACHE=off` to build
everything): the frontend bundle and the Linux payloads are reused only when the content of every
input, tracked or not, is unchanged, and each restored file is checked against the entry's manifest.
Releases never use it. A project the session server starts to reference, or a file it links from
outside those projects, goes into `DEPLOY_PAYLOAD_INPUTS`; `scripts/tests/deploy-cache.test.sh` fails
when one is missing. A reused payload is stamped with the last commit that changed its inputs, so a
change to the window alone leaves the payload hash, and every remote daemon, as it was. The push
compares files by size and a time made from their content, so it sends only what changed. Run it on
a fleet runner under one `--name` (`tablet-deploy`), whose worktree keeps bin/obj warm.
`push-windows.sh --build-only` builds and verifies without touching a machine, and every `==>` line
carries the seconds since the start.

**`dotnet publish` does not clean its output**, so a stale package ships silently. Both
publish paths `rm -rf` the output dir first; this is how six-month-old session servers got
into a "fresh" build.

**The Windows install swaps directories, and replaces files in place only when it must.**
`install-windows.ps1` stages and verifies `<app>.new`, then renames the install aside and the stage
in. On a tablet that rename was refused on every deploy with every BeagleTerm process stopped, no
file held and every subdirectory renamable: something the account cannot see (Defender, the
indexer, a SYSTEM service) held the directory ITSELF. When the move is refused, nothing runs from
the directory and no file in it is open, the install replaces files in place: each overwritten or
removed file goes to `<app>.rollback-<stamp>` first, every step is journaled before it is taken,
the result is checked (count, sizes, `verify-package.ps1`), and any failure puts every touched file
back. A rollback directory still marked `in-progress` (a killed run) is restored by the next install
before anything else; any other is deleted. The output says which path ran and the move's real
exception. Launchers never start the GUI or the web host in the install directory, and the
processes leave it at start-up (`LaunchDirectory`): every child inherits the working directory,
and one inside the install pins it.

**The FD and SC session-server flavors must not share `bin`/`obj`.** Both publish for
`linux-x64`, so by default they build into the same `bin/<cfg>/net10.0/linux-x64/`, and the
SDK's deps.json generator is incremental on inputs that do not include `SelfContained` — the
second publish ships the first flavor's `BeagleTerm.SessionServer.deps.json`. An FD payload
carrying the SC file lists runtime pack assets, so the host looks for `libcoreclr.so` beside the
app and every WSL/SSH FD daemon dies at startup with *"Could not resolve CoreCLR path"* while
every Windows build is green (and `dotnet --version` on the host looks fine, so the SC fallback
is never chosen). The three publish sites (`BeagleTerm.csproj`, `scripts/build.sh`,
`scripts/build-session-server-payloads.sh`) pin the FD flavor's `OutputPath` /
`IntermediateOutputPath` to `…/linux-x64-fd/` and fail if the FD deps.json mentions
`runtimepack`. Diagnose a dead FD daemon with `DOTNET_HOST_TRACE=1 dotnet …SessionServer.dll`:
the tell is `is_framework_dependent=0` while the runtimeconfig says framework-dependent.

**Every test failure is recorded, permanently.** `tman gate` / `test` / `testf` / `vitest` all run
through `scripts/run-tests.ps1`, which writes two things under `test-results/` (gitignored):
`failures.jsonl`, an append-only record of every failed test across every run forever, and
`runs/<runId>.{trx,vitest.json}` holding the runner's own full messages and stack traces. Retention
is by OUTCOME, not age — a green run's artifacts are deleted immediately, a failing run's are kept
indefinitely — so growth is bounded by how many failures you actually have and no detail is ever
aged out from under an investigation. A nonzero exit with no parsed failures (build error, crashed
host, empty filter) is recorded too, which is precisely the case where console scrollback used to
be the only evidence.

This exists because a single failure in one gate run out of five could not be attributed
afterwards: the scrollback had already been truncated and the run was gone. `Select-String
<TestName> test-results/failures.jsonl` now answers "has this ever failed, and how often" — the
question you cannot answer from a green run.

**A run's temp files live under one root, removed when the run ends.** `run-tests.ps1` and
`run-e2e.ps1` create `<temp>/beagle-run-<runId>/` (`scripts/run-temp.ps1`) with an `owner.json`
(pid + process start ticks + machine, judged as `DeployLockOwner` judges a deploy lock) and delete
it in a `finally`, pass or fail; each run first sweeps roots whose owner is provably gone, skipping
anything still open (nothing is force-closed). Test code reaches it through `TestTemp.Root`
(`BEAGLE_TEST_TEMP_ROOT`; a host started outside the wrapper makes its own
`beagle-run-th-<random>`) and specs through `e2eTmpdir()` (`BEAGLE_E2E_TEMP_ROOT`). **TEMP itself
is never redirected**: socket paths, daemon discovery and bctl are derived from it, so a
redirected TEMP sends a spec's bctl looking for the daemon inside the run root. A new temp
file or directory in a test goes through those two, never `Path.GetTempPath()` / `tmpdir()`.
Windows does not empty %TEMP% on its own; before this the unit suite left ~500 `beagle-test-*.db`
files a day on a Windows box.

**State models are the tests and the state documentation.** A lifecycle (a lease, a message, an answer, a hand-over) gets
a statewalk model in `tests/Statewalk/models`, driven against the daemon's own handlers (`fleet-run -- testwalk --tier
models`; `tests/Statewalk/README.md`), and its page in `docs/states/` is generated from it with `tman state-docs`. Never
edit a page or describe the same states by hand elsewhere: link the page. `StateDocsTests` (gate) fails when they differ.

**A hang is a named failure, never a silent run.** The full suite used to hang intermittently until
tman's cap killed it at 15m, and that left NOTHING: the record is written after `dotnet` returns,
tman kills only the pwsh wrapper, and the orphaned testhost ran on. Three layers now, innermost
first: `--blame-hang` (4m of inactivity, `BEAGLE_TEST_HANG_TIMEOUT`) kills the host and the tests in
flight are recorded from blame's sequence file; the wrapper's own watchdog (17m,
`BEAGLE_TEST_WATCHDOG`) kills the whole process tree and records the run; and a
`runs/<runId>.running.json` sentinel lets the NEXT invocation record a run killed from outside.
tman's cap (20m) is deliberately above the watchdog — whichever layer fires must be one that can
still write the record. Every run, green included, also appends to `test-results/runs.jsonl` with
its commit and dirty flag: a flake is a test that failed and passed on the same clean commit, and
the passing half used to leave no trace.

**A time limit decides nothing.** A test waits for an outcome bounded by `TestTimeouts.Hang` (2m, so
a missed message fails instead of hanging), drives a fake clock when it is about time, and reports a
duration it cares about through `PerfBudget` (vitest: `perfBudget`), which records an overrun in
`test-results/perf-budgets.jsonl` and a CI `::warning::` and never fails the test. `tman budgets`
ranks overruns by how many runs and machines saw them: repeated across machines is slow code, once is
load. Hygiene rule R8 refuses a short literal limit in a wait or assertion
(`.claude/rules/test-hygiene.md`).

**The fast gate excludes whole namespaces** (`.Integration.`, `.SessionServer.`,
`.Acp.`, `.PowerShell.Git.`) and the `Integration` category. Note that the daemon tests under
`tests/BeagleTerm.Tests/SessionServer/` are in namespace `BeagleTerm.Tests.Sessions`, so the
`.SessionServer.` exclusion matches nothing; those of them WITHOUT `[Trait("Category",
"Integration")]` run in the gate, the in-process TCP server ones run under `tman test`. The
namespace exclusions exist for the agent-process suites, so **a pure-logic test must not be put in
`.Acp.`** — it silently never runs (`AgentExecutableResolverTests` sat there
ungated until it was moved to `BeagleTerm.Tests.AgentResolver`). `.PowerShell.Git.` is split:
the security suites (`GitRpcHandlerTests`, `GitProxyTests`, `GitServiceTests`,
`ProcessRunnerSecurityTests`) and `GitFunctionIntegrationTests` run under `tman security`; the
whole namespace runs under `tman test`. Run the excluded ones with
`tman testf 'FullyQualifiedName~.Acp.'`
(no `--` — tman forwards it literally and `dotnet test` then prints its help). A criterion "proven" by a filter that excludes its own tests is false assurance —
run the specific filter too and confirm a nonzero count.

**SSH E2E needs `backend-e2e`, not `backend`.** It supplies two things a plain dev backend
lacks, plus `BEAGLE_AUTO_REPLACE_SERVER=1`: a connect that finds a WSL/SSH daemon running a
DIFFERENT build asks the user before replacing it (`IServerReplacementConfirmer`), and a headless
run has nobody to answer, so after any rebuild every remote connect timed out on the question,
declined, and attached to the stale daemon — the tests were green against last build's server.
The switch is the documented headless auto-approve; never set it for a real user. `-SshTestState` points at `tests/playwright/.ssh-test-state/` so `beagle-test-ssh*`
resolves — `playwright.config.ts` injects those vars only for the backend *it* starts (CI
webServer) — and never touches user/system SSH files. `-IsolatedRuntime` gives the run its own
**instance** (`BEAGLETERM_INSTANCE=e2e`), which is its own socket namespace, its own database, its
own debug-log directory and, on every WSL/SSH host, its own `~/.beagle-term-e2e`. The dev backend
is its own instance too (`dev`, defaulted by `start-backend.ps1`/`.sh`); only the **installed app**
(and anything started with `BEAGLETERM_INSTANCE=default`) is `default`. Symptom when two copies
share an instance: a different E2E test fails on each run, because the tests are sometimes driving
a daemon spawned by another build instead of the tree under test.

**`backend-e2e` also unlocks the secrets vault with a test passphrase.** On Windows the vault key is
wrapped by DPAPI, and DPAPI refuses the key-authenticated SSH logon the E2E boxes run the backend under
("Access is denied" from a one-line `ProtectedData.Protect`). So no vault opened there, and every
secrets spec could only skip. `start-backend.ps1 -IsolatedRuntime` (and `playwright.config.ts` for a
CI-started backend) sets `BEAGLE_E2E_VAULT_PASSPHRASE` to a fixed test value. The daemon honours it
only when the instance is `e2e` (`SecretKeyProtectors.ForInstance`): it then wraps that instance's vault
key with the passphrase (`PassphraseKeyProtector`, `vault.key.passphrase` in the e2e vault directory),
logs `TEST UNLOCK` once without the value, and Settings says so. On `default`, `dev` or any other
instance the variable is logged as ignored, and the OS protects the vault as always. Like
`BEAGLE_AUTO_REPLACE_SERVER`, never set it for a real user. The `secrets-backup` spec still skips, with
the reason, when a daemon has no vault, which is what a backend without the switch looks like.

**Instance isolation is both halves or neither — locally AND on every remote host.**
`BeagleTermPaths` scopes the database AND the socket namespace off one instance name, because
isolating either alone leaves a hole: separate databases but a shared daemon means one instance can
still reach the other's PTY sessions through ids it happened to learn; a separate socket but a
shared database means two daemons writing the same desktop rows. Default (`default`) keeps the
historical paths so an upgrade orphans nobody; naming an instance moves it to
`~/.config/beagleterm/instances/<name>/` and suffixes the socket directory. Names are normalised
before they become a path component — they also land in a Unix socket path, and `sun_path` is a
hard 108 bytes that fails `bind()` rather than truncating.

Remote daemons follow the GUI's instance (`RemoteHostLayout`, the one owner of the remote layout).
They used to be "always the default instance", so the installed app and every dev build deployed
into one `~/.beagle-term`, bound one socket and took one deploy lock — each found the other's
daemon on a different build and asked to replace it, and an unanswered question left one running
on the other's server. Now the default instance keeps exactly the historical remote paths
(`~/.beagle-term`, `$XDG_RUNTIME_DIR/beagle-term` else `/tmp/beagle-term-<user>`,
`~/.beagle-term.deploy.lock`, `~/.beagle-term/server.log`), and a named one gets `~/.beagle-term-<name>`
(payload, version markers, and the daemon's `server.log`), a `-<name>` socket directory (pid file, key), `~/.beagle-term-<name>.deploy.lock`, and a
daemon + `--attach` relay launched with `env BEAGLETERM_INSTANCE=<name>` so the daemon scopes its
socket, data and transcripts the same way. Every host script is built from it — never spell
`.beagle-term` in a script again. The socket prologue mirrors `SocketPathBuilder`'s `sun_path`
fallbacks with the digests computed GUI-side. `RemoteHostLayoutWslTests` runs the generated
scripts in WSL against a temp `$HOME`. The daemon's log is the one path the DAEMON computes for
itself (`ServerLog`), so the directory rule lives in `BeagleTermPaths.ServerDirNameFor` and
`RemoteHostLayout` publishes it (`ServerLogPath`): a named instance's log used to be
`~/.beagle-term/server-<name>.log`, inside the default instance's directory, which a default WSL
redeploy replaced whole. Both transports' redeploys now clear the install directory but keep its
`*.log` files.

The first `dev` start copies the default `sessions.db` (and WAL) into `instances/dev` once — a copy,
never a move. Debug logs follow the instance too: `%APPDATA%\BeagleTerm` for `default`,
`%APPDATA%\BeagleTerm\instances\<name>` otherwise (`DiagnosticLog.DirectoryFor`).

**Every location has one owner: `BeagleTermPaths`, reading `PathSettings`** (`BeagleTerm.Core/Utilities`).
A user can move each folder (runtime, data, state, logs, crash, transcripts, history, plugins). They do it
with a `BEAGLE_*_DIR` variable or a line in `~/.config/beagleterm/paths.conf` (or the file `BEAGLE_PATHS_FILE`
names). A variable takes precedence over the file, and the file over the default. A named instance gets
`<root>/instances/<name>` under each configured root; under the runtime root it gets `<root>/<name>`,
because that path counts against the socket limit. Never compute an app location anywhere else. Add a
setting to `PathSettings.All`, put its rule on `BeagleTermPaths`, and call that.

Socket paths fall back in a fixed order (`SocketPathBuilder.Build`/`CandidateDirectories`):

1. The natural name.
2. A digest name.
3. For a named instance, a compact instance directory.
4. A `bt-<8 hex>` short folder beside the default one.
5. `SocketPathTooLongException`, which the crash screen explains (set `runtime`).

A configured runtime root is never fallen back from. Three implementations must agree:

- the C# rules;
- `bctl`'s Go mirror (`tools/bctl/paths.go`);
- the host prologue (`RemoteHostLayout.BuildSocketPathPrologue`), which reads the host's own `runtime` key with `sed` and computes the `bt-` digest with `sha256sum`.

All three are held to `tests/fixtures/paths-vectors.json`:

- `PathSettingsTests`;
- `paths_test.go`;
- `RemoteHostLayoutShellTests`, which runs the prologue in a real `sh`.

Change the rule, the vectors and all three together. The test assembly and the Go `TestMain` point
`BEAGLE_PATHS_FILE` at a missing file, so a developer's own `paths.conf` can't steer the suite.
To see where every location is and which setting decided it, run `BeagleTerm.SessionServer --paths`
or `bctl paths`.

**Tests must never construct `SessionStore()` or `ServiceContainer(sm)` without a store.** The
parameterless constructor opens the developer's REAL `~/.config/beagleterm/sessions.db` and runs
migrations against it. `ServiceContainerTests` and `EventBridgeDisposeTests` did exactly that, so
every `tman gate` silently migrated the live database. It hid for seven migrations because none of
them removed anything; the eighth rebuilt a table and the installed build could no longer read it.
Use `TempStore.Create()`. **The same goes for the daemon: never `new SessionServer()` in a test.**
That is the production remote-mode constructor; it opens `<data dir>/desktops.db` (migrating it),
the real `sessions.kdl` and the real transcripts directory. `InProcessSessionServer` and six other daemon suites used it, so
every in-process suite migrated the live daemon database — and once a newer build had moved
`desktops.db` past this tree's schema, `SharedSessionServerFixture` failed every test on that
machine. Use `SessionServer.CreateIsolatedForTests()` (remote mode, auth key, everything in a temp
dir removed on dispose) or a nonzero-seed `SessionServer(port)`. `TestHygieneInvariantTests.R7`
fails on a parameterless `SessionStore()`, `SessionRegistry()` or `SessionServer()` in tests. The store opens with `synchronous = NORMAL` (WAL): FULL fsynced every
commit, which was 7.7 ms of each history insert in the app and most of the time of every
store-backed test. Under WAL, NORMAL cannot corrupt the database; what it gives up is the last
commit or two across an OS crash or power loss, never across an app crash.

**Where the gate's time went, and the patterns that took it back.** `pwsh scripts/test-timings.ps1`
prints the test phase, the **serial tail** (time after the last moment two tests overlapped — the
`DisableParallelization` collections, which xUnit runs alone after everything else) and the
classes in it. Things that cost seconds per test and their fixes, in tests that must keep proving
the same thing: a connect to a CLOSED loopback port costs ~2s on Windows (a refused SYN is
retried) — use `Helpers/RejectingLoopbackPort`, which accepts and resets; a production budget on
a give-up path (`ContextWait`, `VerifyTimeoutOverrideMs`, `SessionStore.OverrideBusyTimeoutForTests`)
— shorten it in the test, keep the production value pinned elsewhere; a deadline or heartbeat
test — `FakeTimeProvider`; a loop's backoff — `RemoteConnectionManagerBase.BackoffTime` with
`Helpers/CompressedTimeProvider`. Membership in a `DisableParallelization` collection is the
expensive part of a slow test: put only what needs to run alone there (`PsRunspaceSerial` is a
plain collection, serial with itself only; the latency-bound runspace tests live in
`TimingSensitive`).

**The dev backend needs its per-launch token** (`DevServerToken`). Every WebSocket upgrade and every HTTP route
but `/` and `/health*` on :5280 must carry `X-Beagle-Dev-Token`, or get 401: the Origin check holds off a browser
page, but any local process of any user sends no Origin. `scripts/start-backend.*` name the file
(`BEAGLE_DEV_TOKEN_FILE`, default `<repo>/.beagle-dev/devserver-<port>.token`, directory 0700, file 0600); the
backend writes a fresh token there **once it has the port**, and removes it before it lets the port go, so a second
backend that cannot listen never costs the first its clients. A backend run from the source tree without the variable
uses the same file, so a bare `dotnet run --dev-server` works with `pnpm dev`; one outside a source tree writes it under
its state directory and logs the path. A folder the variable names that already exists is checked, never changed.
Vite's proxy adds the header (`src/dev-server/dev-token.ts`) only to the dev page's own requests: loopback Host and
Origin on the port Vite listens on, and, on Linux, a connection the kernel says is this user's process. A script that
wants the backend reads the token file and connects to it, as the E2E suite does (`fixtures/dev-token.ts`); it gets
nothing through :5273. The page and the agnt proxy never see the token. Only `/health*` is reached directly by
`run-e2e.ps1`, tman and agnt.

**The frontend must bind IPv4.** Bare `pnpm dev` binds `::1`, and `BASE_URL=http://127.0.0.1:5273`
then cannot reach it — every test fails at `waitForSession` as if the app were dead. The
`frontend` alias passes `--host 127.0.0.1`.

**The open Program Question / Edit protocols are a second endpoint, not the daemon's RPC.**
`docs/protocols/program-question.md` and `program-edit.md` are terminal-neutral specs; BeagleTerm implements them in
`SessionServer/ProgramQuestion/`. Each production daemon listens on `pq-<its socket name>` beside its own socket
(a per-user named pipe on Windows; `ProgramQuestionListener`), and every `process.*` terminal gets
`PROGRAM_QUESTION_SOCKET`, its own `PROGRAM_QUESTION_TOKEN` (`ProcessTokens.IssueQuestion` — a different secret from
`BEAGLE_PROCESS_TOKEN`, same redaction, revoked with the process) and `PROGRAM_QUESTION_ASK` (the `program-ask` copy of
bctl). A round IS a post (`PostRound` on `Post.Round`): filed, marked and dismissed by the post store, answered by
the window through `post:answer` (`answers` / `edit`), its protocol state read off the post by `RoundState.Of` — the
one mapping. `ProgramQuestionService` owns only the protocol: token, strict wire (`QuestionRound`), round ids,
key-replace per owner, binding (connection / process with start time), expiry, waits and limits. There is no answer
method on the wire, and the recommendation is never preselected. Clients: `program-ask` / `bctl ask`,
`bctl notice post` and the MCP `notice_post` / `notice_wait` for a plain question (same fallback to a notice),
`bctl edit --wait` (an `$EDITOR`), and `bctl edit --against PATH | --git REV` (a diff offer: `EditDiff`
reads both sides only when the window asks, through `post.roundDiff`, the other path through the same checked open
and a revision with `git show` under hook/fsmonitor/optional-lock switches that change nothing). The window's editor
reports `conflict` when the user ends a round from a save conflict (`FileEditor` `onEndRound`), and the editor's link
to its round (`edit-rounds`) rides in the editor attachment's `payload.round`, so a reload reopens the editor still
answering the round instead of leaving it open with nobody to close it.

**Agent skills have one source: `tools/bctl/agent-plugin/`** — a Claude Code marketplace
holding the `beagleterm` plugin (skills + `bctl mcp`). `bctl` embeds it (`skill`, `plugin
install`, `agents setup` for claude/codex/opencode/gemini/copilot), the repo-root
`.claude-plugin/marketplace.json` points at it, and packages ship it as `agent-plugin/` beside
`bctl` so the daemon can name it in each terminal's `CLAUDE_CODE_PLUGIN_DIRS`
(`AgentPluginEnvironment`; session-only, writes no config, `BEAGLE_AGENT_PLUGIN=off`). Edit the
SKILL.md files, never a Go string; `agent_plugin_test.go` fails on drift or a verb main.go lacks.

**The CLI is `bctl`; `beaglectl` is a shim for its old name** (`tools/bctl/cmd/beaglectl`): it runs the
`bctl` beside it with the same arguments and exit code, prints one deprecation line a day on stderr and
none for `beaglectl mcp`, and ships next to `bctl` in every package and host payload. Name the tool in
code through `CliTool` (C#) or `cliName` (Go), never a literal; `legacyCLIName` / `CliTool.LegacyName`
exist only so configs an older release wrote are recognised and rewritten to `bctl`. Never write the old
name into anything new. The shim goes once nothing calls `beaglectl`.

**Claude Code runs on its fullscreen renderer in every terminal** (`ClaudeRendererEnvironment`,
beside `AgentPluginEnvironment` in `PtyEnvironment.Build`; session-only, writes no config). Claude
Code has two renderers: classic writes the conversation into the normal screen and its scrollback,
fullscreen (`tui: "fullscreen"`) draws on the alternate screen with its own virtualized history and
takes the mouse wheel. Fullscreen is the one this terminal holds exactly — a reattach paints the
daemon's screen, which is all an alternate-screen program has, while classic history is scrollback
the daemon keeps only `BEAGLE_SCREEN_SCROLLBACK` lines of. Claude Code also turns fullscreen off by
itself on some hosts (Windows over SSH, its boot canary). The daemon sets Claude Code's documented
per-session switch `CLAUDE_CODE_NO_FLICKER` (`1` fullscreen, `0` classic; it outranks the saved
`tui` setting for that process only). The choice is `fullscreen` (default) `| classic | off`, first
match wins: a `CLAUDE_CODE_NO_FLICKER` or `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN` already in the
terminal's environment, or set or unset on the session (the user's, left alone); `BEAGLE_CLAUDE_TUI`
on the daemon or the session; the window's setting (Settings > Shell, `settings.claude.tui`, sent on
`sm.connect` as `claudeTui` and kept on the session manager). Claude Code's "Try the new fullscreen
renderer?" dialog is offered only to a session that started classic with no saved `tui`, so the
default never sees it; nothing suppresses it by variable (its count is `fullscreenUpsellSeenCount` in
`~/.claude.json`, three launches or "Not now"), and we write no config, so `classic` may still see it. So a claude block has no xterm scrollbar by design: its
history is Claude's own (wheel, PgUp/PgDn, Ctrl+O transcript; `[` there writes it to scrollback).

## CI

**Pull requests merge in batches, and the slow jobs run on the batch only.** `test`, `test (linux integration)` and the smoke do
not run on a pull request of this repository. Label it **`merge-ready`** once its own checks (frontend, lints, models, installers)
are green and it is reviewed: the fleet's merge-batch service merges up to five labelled pull requests onto main's tip as one
commit, pushes it as `merge-batch/<id>`, and `merge-batch.yml` runs every check on it once. Green: main moves to exactly that
commit and the pull requests show as merged. Red: the batch is split until the one that breaks it is alone; it gets a comment and
loses the label. **Never merge by hand**: `main` moving under a batch makes it start again. A labelled pull request that cannot
join gets a comment or a notice with the reason. To run the slow jobs on a branch before that, for Windows code say:
`gh workflow run dotnet-tests.yml --ref <branch>`. Forks' pull requests run everything themselves on GitHub-hosted machines and are
merged by a maintainer. `scripts/ci/windows-checks-needed.sh` holds the rule. On a pull request no check is then named `test`, so the
required `test` stays pending: that is how a merge past the batch shows. A new check goes in a workflow `merge-batch.yml` calls, and
its job name in the service's list of jobs a batch must have run.
**The rules run first.** `hygiene` (hygiene.yml, hosted, about 3 minutes) runs every test under `Hygiene/` and the tree scans on each
ready pull request merged with main, and in each merge batch, where a failure stops the whole run. Before you label a pull request, check
that this is green on its latest commit; if main has moved a lot since, update the branch first.
**A draft runs the GitHub-hosted lints only.** `frontend`, `models` and the tree scans start when it is marked ready
(`ready_for_review`), so keep a stack in draft until it is meant to merge. A job a draft skips has an expression for a name: a
skipped required check counts as passed under a fixed one (`WorkflowDraftInvariantTests`).
**A pull request that touches only frontend or E2E files no test reads skips the Windows .NET job.**
`scripts/ci/dotnet-checks-needed.sh` (base branch) matches paths by prefix: under `src/BeagleTerm.Frontend/` or
`tests/playwright/`, a file is an input of `test` only if `scripts/ci/dotnet-suite-reads.txt` has a `read` line for
it; otherwise only the tests that scan those trees as text (`scan` lines) run, on Linux, as the job `test-scanners`
under the name `test`. `DotnetSuiteReadsTests` fails when a test file names either tree and the list does not
account for it: a test that starts reading a frontend or spec file needs a `read` line, or a change to that file
merges without the test run. (The old rule's `src/*` crossed `/`, so every frontend or spec change ran the whole
Windows suite: 9 of 60 merged PRs, 2026-12-20.)
**`test` is one build and four shards.** `test build` builds the Windows suite once and lists its tests; `test shard 1..4` run
at the same time on whichever Windows runners are free, each with the filter `scripts/ci/test-shards.ps1` makes from
`scripts/ci/test-shards.txt`; a shard runs its share of the gate and of the rest in two processes, as `tman gate` and the rest of the suite do; `test` is green only when every shard passed and together they ran exactly the listed tests, each
once. A new test class needs no line there (shard 1 takes what no line names). When a shard runs long, download the runs'
`dotnet-test-results-*` and write the map anew: `pwsh scripts/ci/test-shards.ps1 -Plan a.trx,b.trx,...`.
`test (linux integration)` runs when `test` does: the tests outside the gate, on Linux, where the Linux-only ones
(live upgrade, job control, the PTY host) are not skipped. `batch-gate` reads it.

**A Windows job's `timeout-minutes` must cover the queue as well as the work.** On a self-hosted runner the
wait for room on the machine (up to 95m) is the job's first step, "Set up runner". A job that ended `cancelled`
there, with no later step and no log, waited out its limit: no test hung. Bound the work with step limits.

## Architecture

**Session server is the source of truth** (tmux model). It owns PTY sessions, AI chat,
desktop layout, and execution history; they survive GUI death and reconnects. The GUI is a
thin attach/detach client that owns no critical state. Remote `/commands` use remote
resources — `/claude` on a WSL workspace runs the CLI on that WSL host.

Migrated and server-owned today: PTY sessions, agent chats (`AcpRpcHandler` for `/acp`;
`/claude` rides `process.spawn` on a pipe, not `AiRpcHandler` — see below),
desktop layout (`Services/Layout/LayoutService.cs` + `App/Handlers/LayoutHandler.cs`), execution
history (`SmRpcHandler.sm.getHistory`).

**Ownership is not lifetime.** A client disconnect must RELEASE a session, never close it.
`AgentSessionJournal` holds that split for the journaled agent surfaces (`/acp`, and the unused
`ai.*`): `CleanupClient` detaches,
notifications buffer into a byte-capped ring while nobody is attached, and `*.list` / `*.attach`
/ `*.detach` bring a session back with its transcript replayed. Only sessions whose agent has
**exited** age out of the live journal, and aging out keeps the transcript: the entry becomes the
`recovered` one a restart would read back (`AgentSessionJournal.PruneExited`); a
detached-but-running one is never swept. Each surface used to keep a
`sessionId → clientId` map whose removal doubled as "close the agent", so a reload killed a
running agent while the PTY sessions beside it survived by design.

Survival is server-wide; **restore covers both agent chats** — `/acp` (journaled) and `/claude`
(pipes). The GUI records the desktop linkage when a chat binds (`kind: 'acp'` / `'claude'`), owned
by the chat slot's own `ownerProcessId` — never resolved from the session manager, which matched an
unconnected tile and attributed the chat to the wrong pane. On desktop restore it verifies each
surface against what actually owns it: ACP against its journal (`acp:list`/`acp:attach` — one
list/verify/queue pass per kind, `queueKindRestores`), then reattach with the transcript replayed behind a synthesized `*.created`
carrying the attach's correlationId (order is load bearing: the frontend binds on created and
drops events for unknown sessions). `/claude` has no journal — it rides a **pipes** process — so
it is verified against `sm:list-processes` and reattached with `process:attach`, whose replay for
a pipe is the ring itself: a pipes `ManagedProcess` has no screen, its ring is a retained
transcript (session-scale budget, delivery advances a watermark instead of consuming), and every
attach replays it from the top — the wire client is the GUI backend's bridge, a multiplexer whose
identity survives a page reload, so "same client" can never mean "same reader"; only a fresh,
empty panel sends `process:attach` for a pipe, which is what makes the replay safe. A chat whose
recorded owner is no longer on the desktop — `LayoutService.RemoveProcess` keeps attachment rows —
is adopted by the desktop's foreground process instead of dropped, and a PTY tile queues its own
recorded chats once its session is up. A desktop left with no process able to connect — none at
all, or only an inert legacy PTY tile — cannot verify them, so its recorded chats are reported to
interruptions rather than dropped; no recorded agent is silently skipped. `ai.*` has no
production caller so nothing restores it, and nothing calls `*.detach` — a client disconnect is
what detaches.

**A `kind: 'copilot'` record is a legacy transcript, never a session.** BeagleTerm used to run
GitHub Copilot through the Copilot SDK (`/pilot`); that surface is gone — the Copilot CLI is an
ACP agent now (`/acp copilot`) — but desktops still hold its attachment rows and hosts still hold
its `copilot` transcripts. Restore does not list or attach them: it asks `copilot:transcript`
(daemon `copilot.transcript {sessionId}`, `LegacyCopilotTranscripts`, read-only) per record. Found,
the chat reopens READ-ONLY over the transcript with a standing notice and **Start an ACP chat**,
which opens a new `/acp copilot` chat beside it under the same owner; not found, the record goes
to `interruptions` (`daemon-restarted`), never silently dropped. Closing it forgets the layout row
only — the transcript stays on disk, like every transcript. Shutdown counts it as stopped without
an RPC (nothing runs). Old `copilot` resume records are ignored and no new ones are written.

**`/acp <agent>` names the agent; the daemon knows the flags.** `AcpAgentRegistry` (`BeagleTerm.Core/Acp`)
is the one table: `copilot` → `copilot --acp --stdio` (GitHub Copilot CLI), `agy` → `agy acp`
(Antigravity), `opencode` → `opencode acp` (bare `/acp`, and `BEAGLE_ACP_COMMAND` overrides that
default), `codex` → `codex-acp` (the official adapter, no args), `cursor` → `agent acp` (Cursor
CLI). Any other command line launches verbatim (`/acp my-agent --serve`); an explicit argument list
is never appended to. Gemini CLI is end-of-life (Antigravity replaced it):
`gemini` and `goose` stay as silent legacy mappings, never offered. A built-in agent missing from the
host fails `acp.create` with how to install it and sign in, on the existing `acp:error` path. There is
no `/pilot`, `/copilot` or per-agent shortcut, and the one-shot `/summarize` `/explain` `/fix`
`/translate` `/rewrite` `/extract` went with the Copilot SDK they ran on.

**The bridge is the lifetime boundary.** Whatever runs in a session server outlives the GUI;
whatever runs in the GUI dies with it. So `ConnectionKey != "local"` is not a style violation,
it is a lifetime switch — it is what made a local `/acp` die on reload while the identical WSL
one lived. `AcpMessageHandler.ResolveChannel` takes the bridge whenever the session has a context;
`LocalAcpChannel` in the GUI is the no-bridge fallback, not the local path.

**An `/acp` chat's permission level is the daemon's, and Allow all is the user's.** Ask / Accept edits / Allow all
(`AcpPermissionPolicy`, `AcpPermissionAuthority`) are applied by the daemon answering `session/request_permission`
with the agent's allow-ONCE option, each journaled as `acp.permissionAutoApproved` — never by launching the agent with
its own skip flag, which would send no requests and leave no record. A typed flag (`AcpAgentDefinition.AllowAllFlags`)
is taken off the launch line and becomes the level. No level ever selects an agent's own
bypass mode (it would stop asking), and only a window may put an agent in one (`acp.setConfigOption`). Only a window sets Allow all; a chat that `chat open` opened
without the user's Allow says `openedByCaller` and never starts there, whether the level was asked for, typed in
`agent`, remembered or the default. A resume continues at the conversation's own recorded level and never raises it.

**"BeagleTerm reviews" is a filter on requests, never a sandbox, and it only ever says allow or ask.**
`BeagleTerm.Core/Review/ActionReviewer` is free of ACP types (`AcpReviewAdapter` is the one place that knows them), so
`/claude` and the phone can use it. Its rules, and the reasons they must hold: an allow list everywhere — a program,
option, variable or request field it does not know is a question; the COMMAND is the only evidence — a title, a
description or an agent's own review mark (agy's `autoReview`) is never read, so nothing an agent or a web page writes
can move a verdict towards allow; a POSIX line is read by the bash parser AND a strict scanner, and a disagreement is a
question; paths are walked through links the way the kernel does. A project command (`npm test`) is allowed only while
the files that DEFINE what it runs match the last commit. `fs/*` calls BeagleTerm itself serves are reviewed too,
because no request announces them. Accept edits uses the same paths: it answers only for ordinary files of the project,
because an agent in its own accept-edits mode asks about exactly the others. agy does not (it changes CI files and creates a
`.bashrc` unasked), so Accept edits keeps it in its Default mode, where it asks, and BeagleTerm's answer does the whole job
(`AcpAgentDefinition.OwnAcceptEditsGoesTooFar`; a new agent like it sets that flag, never a second list of files). A standing answer is made from the request the daemon holds, covers exactly it, and
only the desktop window may add or remove one. Every way round a rule gets a row in `ActionReviewerTests` and the list
in `docs/features/acp-review.md` is checked against the code.

**`ai.*` has no production caller.** `AiSessionManager` / `AiRpcHandler` drive an agent over
plain stdio pipes, and nothing in the app uses them: `/acp` goes through `AcpRpcHandler`, and
`/claude` needs a terminal so it goes through `process.spawn` (`ClaudeChat.svelte` speaks
`process:spawned`, never `ai:*`). The surface is kept and tested; just don't read it as
documentation of how Claude works here.

**Capability plane.** Features that read files or run processes belong here, not in the GUI.
Recipe: DTO in `BeagleTerm.Capabilities` → handler in `SessionServer/Capabilities/` (owns run
*and* parse) → thin proxy in `BeagleTerm/Capabilities/` → renderer. **Zero transport edits.**
Handlers/proxies never name `LocalSessionBridge`/`WslConnection`/`WorkspaceConnection`, and
feature code never branches on `IsRemote`/`IsLocal`. Enforced by
`CapabilityBoundaryInvariantTests` in the fast gate: it fails on the three transport type names
and on `IsRemote`/`IsLocal`/`ConnectionKey` used as a condition, with comments stripped first
(a DTO *property* named `IsRemote` is allowed; branching on one is not).

**An agent's build and test steps on a hub are judged by the daemon, for every agent** (`HubGuard/HubStepGuard`). Where
the host's tman config sets a `run-ceiling` (tman's statement that runs there are held small: the fleet's agent hub),
every terminal gets `hub-guard/` first on PATH: one two-line `sh` shim per tool (`go`, `dotnet`, `npm`, `pnpm`, `yarn`,
`bun`, `cargo`, `pytest`, `make`), written by the daemon, that execs `bctl guard run <tool> -- args`. bctl finds the
real tool past the shims and asks `guard.check`; the daemon walks the asker's parents from `/proc` up to itself, and a
step with an agent process (`AgentProcessDetector.Match`) above it is the agent's: heavy → refused with the
run-ceiling's own `advice` naming the command (exit 126), small → run under tman's cap in `hub-steps`; the user's own
step at a prompt, one that is not a build or test, and one whose asker's environment has the override
(the run-ceiling's `override-env`, on the hub `FLEET_HUB_OK=1`) run as they are. bctl decides nothing and a daemon that does not answer (5s) runs the
tool — fail open, on purpose: a broken guard must never stop a terminal — and leaves one JSON line in the instance's
state directory, `hub-guard-fail-open.jsonl` (tool and first argument only, 1 MB then one `.1` generation), so a guard
that is not guarding is a record, not a mystery. This replaced relying on per-agent hooks: Claude Code's PreToolUse hook covered Claude only, codex runs a hook
only after a per-user trust step, opencode and agy have none, and on 2026-12-18 codex sessions ran raw `go test` /
`go vet` on the hub at 80-86% CPU. It is a guard against an agent's ordinary command line, not a sandbox (an absolute
path or `python -m pytest` passes it; tman's run-ceiling still caps every run). `BEAGLE_HUB_GUARD=off` (daemon or
session) turns it off, `on` turns it on without a run-ceiling; only the real daemon writes shims
(`HubStepGuard.ShimRoot`), so no test reads a developer's tman config.

**Transports.** `WorkspaceConnection` (SSH, Tmds.Ssh) and `WslConnection` share
`RemoteConnectionBase` (bridge/watchdog/verify) and `RemoteConnectionManagerBase`
(reconnect/backoff/locks). SSH deliberately keeps a richer reconnect path than WSL via
overridable hooks — base defaults encode the lean WSL behavior, so a missed hook degrades
toward WSL rather than silently granting it SSH's events. Don't unify the asymmetries:
verify budgets (SSH 5s / WSL 15s) and connect timeouts (SSH 120s / WSL 180s) differ on
purpose.

**A transport decision has one owner.** Three things used to be re-decided in whichever service
needed them, and each set of copies had drifted:

- *What a config is* — `TransportConfig.Kind` / `ConnectionKey` / `Uri` / `HostLabel`. These were
  `config switch` blocks in both connection managers, the PTY transport, `BridgeSessionContext`
  and `SessionTransportRegistry`; one keyed local as `"local"` and another as null, and the WSL
  default distro was `"default"`, `"wsl"` or `"WSL"` by file. `ConnectionKey` is null for a
  transport with no session server (raw `ssh://`, `docker://`).
- *Which bridge manager serves a session manager or a config* —
  `SessionManagerBridgeResolver.RouteFor` / `ManagerFor`. This lookup was written out six times
  (`SmHandler` ×2, `ProcessHandler` ×2, `DesktopShutdown`, the resolver), each commented as
  mirroring another. A route always yields a usable manager and SAYS what it found (`IsKnown`,
  `HasBridgeManager`); what to do about an unknown id is the caller's policy. The local fallback
  for an unregistered id is load-bearing — the registry is in memory and the local daemon is not,
  so after a backend restart a page's local managers are unregistered here and alive there — but
  it cannot speak for a remote host, so an answer that would be read as proof (`process:attach`'s
  `not-found`) is only given when the route `IsKnown`. Nor may it RUN anything for one: `sm:exec`
  naming an id it does not know is refused `session-manager-gone` before any bridge is asked (the
  page reconnects the tab on its own host and sends the command again), as spawn, input and resize
  already were — an SSH tab whose manager had been retired ran `cd /tmp; Get-Location` on this
  computer and printed `C:\tmp` under the host's badge (`command-host` model).
- *Connection state and the by-key controls* — `ConnectionStateChanged`, `CancelConnect`,
  `TriggerReconnect`, `CancelReconnect`, `Disconnect` are on `ISessionBridgeManager`, addressed by
  connection key; a manager that does not own a key does nothing. So `EventBridge` has one
  forwarder over `ServiceContainer.BridgeManagers` (it had one hand-written copy per transport,
  and the local manager now reports its own state in the shared vocabulary), and
  `TransportResolver` / `ConnectionHandler` address the managers as a set instead of downcasting
  or calling `WorkspaceConnectionManager.Default`. The members are default interface members:
  the base class implements them as virtuals because **a member declared on a derived class does
  not implement an interface listed on its base** — it would silently get the no-op default
  (`TransportIdentityTests` pins this).

- *Which manager serves a config* — `BridgeManagerSet.ManagerFor` (`ServiceContainer.Bridges`).
  `TransportResolver`, `SessionContextManager` and the route resolver each had the switch, and
  they disagreed on a config with no session server: null in one, the SSH manager in another.
- *One reconnect attempt* — `RemoteConnectionManagerBase.TryReconnectAttemptAsync`. Each manager
  wrote its own and they drifted on things neither meant to differ on (WSL posted stage progress
  asynchronously, dropped the stage message, and published a connection whose bootstrap finished
  as the loop was cancelled; SSH built its connection by hand, skipping `CreateConnection`). What
  a transport varies is two hooks — `MapReconnectAttemptState` (SSH reshapes a failed attempt,
  the lean default swallows it) and `OnReconnectAttemptPublished` — never the sequence.
- *An absent host* — `RemoteConnectionManagerBase.Away.cs`, for both transports. A dropped host gets
  the reconnect ramp (30 full attempts, ~13 minutes); after that it is **away**, not failed: probed
  with no end at a capped, jittered interval (30s doubling to 5 min), ATTACH-ONLY — never a deploy, a
  daemon replacement, a daemon start or a credential prompt, and a stopped WSL distro is not booted.
  `HostNeeded` (set in `MessageRouter`: a registered session manager or a desktop row on that host)
  ends it when nothing needs the host; a manager without one gives up at the ramp's end as before.
  `AwayHostPolicy.NeedsUser` failures (sign-in, host key, config, setup) and a cancel stop it. What
  somebody asks for — `sm:connect`, Reconnect (`AskedFor`) — gets a full attempt at once; any other
  request that joins brings the next probe forward. The page is told with `reconnecting` +
  `away` / `lastSeen`; its wording is `awayPhrases` (connection-summary.ts), and nothing spins.
  Its states and the orders that matter are models: `tests/Statewalk/models/host-connection.kdl`,
  `host-connection-ssh.kdl`, `host-stop-race.kdl` and `host-drop-race.kdl`. Change the rule and the model
  together.
- *Leaving a host* — `RemoteConnectionManagerBase.Disconnect`, for both transports. It holds the key, and every
  later connect and every reconnect loop (`StartReconnect`) is refused until the user asks for the host again:
  Reconnect (`TriggerReconnect`), or opening something new there. Each disconnect has an id, which is the hold. A
  request somebody pressed carries `userOpened.seenDisconnects`, the ids its window had heard of (`user-open.ts`,
  `UserOpen`), and `OpenedByUser` lifts the hold only if the current one is among them, so an open sent before the
  press cannot undo it. Never add the fact to a connect the window makes itself (rebind, restore, its own listing).
  A new request that opens something for the user calls `OpenedByUser` in its handler and is added to `UserOpenTests`.
  `ConnectAgain` is Reconnect for a host with nothing open, which leaves no loop to restart.
- *Host scripts* — the socket layout, the stale-socket rule, the dotnet probe
  (`RemoteDotnetProbeScript`) and kill-by-pid-file (`KillDaemonByPidFileScript`) are constants on
  `RemoteConnectionBase`. `ConnectionDoctor` is written once over a host shell plus the config's
  manager and uses those constants: its private copies had drifted until it reported a socket with
  no pid file as STALE and offered to delete it — the removal the connect path had stopped doing
  because it orphaned live daemons. A missing pid file is `UNVERIFIED`, and nothing removes on it.
- *A profile's URI* — `TransportConfigProfileFactory.FromProfile(profile).Uri`. A hand-written
  second mapping spelled a user-less SSH profile `workspace://@host:22`, an empty user that
  nothing downstream filled in.
- *The port an SSH connect uses* — `SshDestinationBuilder` (connect, raw PTY, doctor). A port the
  URI or the alias's `Host` block named is pinned; one nothing named (`PortIsDefaulted`) is left
  out of the destination so Tmds.Ssh takes it from its own reading of `~/.ssh/config` (`Match`,
  `Include`), else 22 — OpenSSH's order. The destination always carried the parse-time port, so a
  Port the one-file parse cannot see was overridden by 22. `ConnectionKey` still carries the
  parse-time port (it is needed before any connect); the host stays the resolved HostName, because
  handing Tmds.Ssh the alias makes it parse the alias's block and it throws on `HostKeyAlias`,
  `ProxyCommand` and other directives it does not implement. (Directives it accepts at one value only,
  such as `CheckHostIP`, are left out by `SshConfigPreprocessor`; `ForwardAgent` / `ForwardX11` are
  switched off in `SshSettingsBuilder`.)
- *The frontend's connection key* — sent by the backend (`connectionKey` / `hostLabel` on
  `sm:connected` and `sm:active-list`, read through `remoteConnectionKey`). The page derived it by
  stripping the URI's scheme, which cannot know what the backend fills in: a default-distro
  `wsl://` keyed as local and followed the local daemon's state, and `workspace://host` never
  matched the `user@host:22` its state is reported under. The backend's kind vocabulary says
  `workspace` where the frontend's says `ssh`; normalise at ingestion (`connectionKindFromString`),
  never with a cast.
- *What a computer is called* — `TransportConfig.ComputerNameFor(reportedHostName)` over
  `ComputerName` (`BeagleTerm.Core/Utilities`). Every daemon reports `hostName` on `health` /
  `sm.connect`; the GUI sends `computerName` on `sm:connected` / `sm:active-list`: the reported name,
  else the SSH alias, else the address; this computer's own name for `local`; `<this computer>
  (WSL <distro>)` for a distro. The page remembers it per key (`hostIdentity`, pref
  `hosts.computers`) and prints EVERY host through `hostLabelOf` / `hostTitleOf` (`host-name.ts`):
  rename, else that name — with the address, user or port added only when two keys reach a computer
  of the same name — else the old fallbacks. One machine used to read `100.64.0.12`,
  `beagle@100.64.0.12` and `basehub` on three surfaces. Display only: keys, URIs and
  records are unchanged. `host-display-invariant.test.ts` fails on a component printing a raw host
  field or URI.

Naming a concrete transport in a composition root is fine. Branching on transport kind in a
second place is the thing to refuse: add the question to the config, the route or the manager
interface, and ask it there.

**Deploy topology.** FD (`linux-x64-fd`, needs .NET 10+) vs SC (`linux-x64`, self-contained).
`ServerDeployment.IsDotNetCompatible` is the **sole** judge — never re-decide it elsewhere.
`ServerDeployment.SelectEmbeddedServer`/`ResolveLocalVersionHash` are the single decision
points for directory selection and the local hash.

**A host is deployed to as it comes.** .NET ends every process on a host without ICU, and a stock
Ubuntu 26.04 has none, so the daemon start and the staged server's check ask for one in `sh`
(`HostIcu`) and, without it, start the server in invariant-globalization mode
(`GlobalizationFallback`). The daemon takes those variables out of its own environment before any
child exists, and gives them back only to itself started again (a live upgrade's successor, a runspace
host): a new place that starts the session server must call `GlobalizationFallback.ApplyTo`. The
relays (`--attach`, `--tcp-relay`, `--upgrade-daemon`, and `bctl`'s) always run without cultures.

`HostPreflight` is the one place that asks what a host has: one script and one judge for SSH and WSL,
run under the deploy lock before anything is uploaded, after a start that failed, by the doctor, and
(read-only) by an attach-only connect that found no server. Its remarks hold the inventory of every
library and tool and what happens without each; a script that starts to use a new tool adds it there or
has a path without it. A host that cannot run the server fails with `HostSetupNeeded`, carrying a typed
`HostSetupProblem`: `HostSetup` composes the words and owns the command for each distribution, and the
host's own output goes to the log whole (`HostSetup.Diagnose` reads a crash the preflight did not
foresee). The window says "needs setup", never "unreachable"; "Install it for me" opens a visible
terminal after showing the command, and nothing else ever runs `sudo`. `HostSetupWatch` then asks the
host again with an attach-only connect, which uploads nothing, and the window reconnects once it can.
A Windows computer is told apart by the FIRST command of a connection (`HostPreflight.WindowsQuestion`, one line
cmd, PowerShell and `sh` all accept): cmd runs the pieces of a POSIX script sent to it, and a Windows sshd answers
later commands of a connection with the first one's result. Never put an exec before it. It is never watched:
the window offers `ssh` in a terminal of this computer and PowerShell remoting instead.
What a host merely goes without (ICU, CA certificates, time zones) is a row in the doctor.

PowerShell remoting answers in the same vocabulary. `PsRemoteConnector.ExplainAsync` asks after a
failed open: over SSH an ordinary exec (`PsRemoteSshProbe`: is PowerShell installed, does it start,
does sshd refuse the subsystem), over WinRM the error code and the port (`PsRemoteWinRm`). The SDK
says only that its ssh process ended, so never classify an SSH failure from its text alone. The
command that edits sshd_config copies it, checks it with `sshd -t` before the restart and puts the
copy back when either fails; keep that order. A WinRM command is only ever shown, with the computer it
runs on and what it opens. `scripts/test-installer-containers.sh` deploys the real payload to stock
images.

**Server-side terminal emulator.** Both PTY id-spaces — `ManagedSession` (`session.*`) and
`ManagedProcess` (`process.*`) — hold a `PtyScreen` fed from the same chunks as their output ring,
under the same `_bufferLock`. Attach and foreground both paint the **current screen**
(`TerminalSerializer`) rather than replaying the ring, then clear it so the client is not shown the
same output twice. The ring is the live-delivery path and the fallback if a snapshot cannot be
produced. One contract, one mechanism: the two id-spaces answered this differently for a while and
only one of them showed a full-screen program correctly. The exception is a **pipes** process
(`process.spawn` with `usePty: false` — `/claude`): a pipe has no screen, so nothing feeds the
emulator, attach never snapshots, and the ring inverts from fallback to mechanism — retained on
delivery (watermark, not removal) and replayed from the top to a new client, because its bytes ARE
the line protocol.

The transcript could only answer "what bytes went past", which is the wrong question: replay cost
grows with history, it can begin mid-escape-sequence once the ring evicts its head, and a
full-screen program's history is thousands of redraws of which only the last matters. Measured:
50 redraw frames reattach in **81 bytes**; 2000 lines of scrolling output in **31 KB**.

Consequences to know: a reattach no longer emits a `[beagleterm: N bytes dropped]` marker (the
screen has no gap to describe), and scrollback is bounded by `BEAGLE_SCREEN_SCROLLBACK` (500
lines) rather than by the ring's byte budget. The emulator is vendored at `third_party/XTerm.NET`
— see its README for provenance and re-sync, and **`EMULATOR-GAPS.md` in the fork for what it does
not implement**. Most gaps fail silently, so read that before debugging a rendering problem.

**A read-only terminal is a process with a screen and no child** (`bctl term create --readonly
--from-stdin`, docs/features/readonly-terminals.md). It is a `ManagedProcess` over a `FeedConnection`
instead of a PTY, so the fed bytes take the pump's path — ring, screen, redaction, attach painting,
`term read`/`watch` — and nothing in that path knows the difference. What differs is decided in three
places only: `TerminalInputWriter` refuses every input (`read-only`) before any policy, `process.feed`
accepts bytes only from the creating connection or the terminal its token proves, and the feed's end
keeps the terminal live with its final screen (idle, "feed ended") unless it was created to close. Never
give it a pid (`Pid` is 0/null, and every signalling path skips that), and never let a feed buffer grow:
a chunk waits while `FeedConnection.PauseBytes` are unread. After a restart the only thing that says a
tile WAS read-only is the daemon-reserved tag `beagle:readonly` on its desktop row (no client may set or
remove it); restore reads it and offers no Restart, because the recorded command is the terminal's title
and running it is exactly the wrong thing. The window's marker and key hint read the daemon's live
`readonly`/`ended` (`readonly-terminals.svelte.ts`) and send nothing from the terminal.

**Inline images survive a reattach while they are on screen.** A sixel (`DCS q`) or iTerm2 image
(`OSC 1337;File=…;inline=1`) moves the window's cursor (@xterm/addon-image) by its height in rows,
so a screen that ignored it painted everything after the image that many rows too high on
reattach, and never the image. The window now sends its cell size in CSS pixels (`cellWidth` /
`cellHeight`, unrounded — the addon divides by exactly this) on `process:spawn` / `attach` /
`resize`; the daemon (`CellPixelSize`) gives it to the PTY as its pixel size on Unix and to the
screen, which sizes the image without decoding it, advances the cursor exactly as the addon does,
records tiles on the cells, and re-emits the raw sequence in a snapshot (`XTerm.Images`). No cell
size → an image moves nothing, as before. Bounds, and what is not restored (scrolled-off,
reflowed, other cell size), are in `EMULATOR-GAPS.md`.

**Nested alternate screens come back intact.** xterm has one alternate screen, so a full-screen
program started from another (vim from less, an agent opening `$EDITOR`, a pager inside a TUI)
returned to the MAIN screen on exit and the outer program's frame was gone until it redrew — and one
that drew once never did. The daemon's emulator stacks them, a deliberate divergence from xterm
(`third_party/XTerm.NET/Terminal.AltScreenStack.cs`, `EMULATOR-GAPS.md` "Deliberate divergences"):
a DIFFERENT, live program entering the alternate screen while in it saves the active one (cells,
cursor, DECSC, kitty flags, modes, images) and starts a fresh one; the owner's exit brings it back;
leaving with nothing saved is the single alternate screen exactly as before. "Who" is
`PtyScreenOwners` (Linux: `tcgetpgrp` on the master, then the youngest live process of that group in
`/proc`, by pid + start time — less runs vim through `system()`, so the group alone cannot tell them
apart), asked only at alternate-screen switches. The same program entering again (`tput smcup`
twice, `initscr` again, a redraw re-asserting the mode) is NOT nesting and gets xterm's one screen:
a naive stack left it a stale layer between its exit and the shell. No source (ConPTY on Windows,
macOS) means no stacking at all. A saved layer whose owner exited is dropped; a blank screen is not
saved; at most 8 layers / 1M cells, oldest dropped with a daemon log line; RIS clears the stack. The window's xterm.js cannot
stack and drops to its main screen on the inner exit, so the restore is a TRIGGER on the repair
path below, not a path of its own: `PtyScreen.AltScreenRestores` moving across a feed marks a
repaint owed (`PtyOutputPump._repaintOwedThroughSeq`), and the holder is sent RIS + the restored
screen in place of the chunks through it — the exit itself never reaches the window. A detached
PTY needs nothing: the attach paints the restored screen and settles the debt. Every snapshot now
paints the normal screen (with scrollback) under the alternate one
(`IncludeNormalUnderAlternate`), or the window would have an empty main screen to return to when the
outer program exits — which an attach in the middle of vim already did.

**A terminal that missed bytes is repainted from the daemon's screen, never left to the next redraw.**
Most TUIs redraw constantly, so a block that lost the start of its stream healed a moment later and
the loss went unseen; a program that draws ONCE and waits — Antigravity's `agy` sign-in menu, a
picker, a pager on a short file — never draws again, and its block sat at "Waiting for agy to draw…"
for good while the daemon's own screen held the menu. Every way the stream reaching a block can
diverge from the process now ends in the same remedy, because the daemon has the screen and the cure
must not depend on having seen byte zero: `InlinePtyTerminal.resyncFromScreen` resets the xterm
through its write queue and has the holder attach again (`processStore.resyncProcess` — the
foreground is left alone), which the daemon answers with the current screen and a fresh flow-control
window. Its triggers: a reconnect (`pty-reattach.ts`), a pre-subscription buffer that lost bytes
(`onOutput`'s `onGap` — the byte cap or the process cap evicted some), and a block bound for
`RESYNC_UNPAINTED_MS` (2.5s, once per bind) with nothing drawn. The daemon does the same on its own
side: a held screen process whose ring overflowed is sent RIS + its screen
(`PtyOutputPump.TryRepaintFrameLocked`) instead of the `[beagleterm: N bytes … dropped]` marker, which
spliced text into a full-screen UI; a pipe still gets neither. `pty-draw-once.spec.ts` is the
regression: a fake that sends agy's terminal queries, draws one alternate-screen menu and then only
re-asserts modes. A new way to lose output gets a trigger here, never its own repair.
The attach paint itself starts with RIS too (`PtyOutputPump.ResumeAsync`, the same frame): output
the pump delivered before a resync's claim is still in flight when the window resets, lands on the
cleared terminal, and a paint without its own reset was then drawn after it — a restarted shell's
prompt twice on one line (`PtyOutputResyncPaintTests`).

**The daemon's working directory is `/` (the system drive's root on Windows), set at launch.** Developer
tools claim processes by working directory: agnt's duplicate scanner, started from `~`, grouped same-named
commands (`dotnet`) under `~` and SIGTERMed all but the lowest pid, and a remote daemon launched from the
SSH/WSL shell's `~` was one of them, taking every terminal with it. `LaunchDirectory.ForDaemon` is the one
rule; `LocalSessionBridge`, the live-upgrade successor and the runspace hosts name it in their start info,
`DaemonStartScript` launches between `cd /` and a `cd` back, the `--attach`/`--tcp-relay` relays start with
`cd /;` (`RemoteHostLayout.FromNeutralDirectory`), and the daemon modes enter it themselves as a backstop.
Nothing for the user runs there: a terminal starts at home or the folder it was asked for, and no fallback in
the daemon may name `Environment.CurrentDirectory` (`LaunchDirectoryTests` fails on one).

**Signal dispositions are inherited, and `SIG_IGN` survives `exec`.** The daemon is started as a
background job over SSH/WSL, and a shell sets `SIGINT`/`SIGQUIT` to `SIG_IGN` for background
jobs. An ignored disposition passes through `exec` — a *handler* does not, it is reset to the
default — so it reached every PTY child and every child of those. Ctrl+C did nothing in any
remote terminal for as long as that was true. `NativeSignals.ClearInheritedSignalIgnores` writes
`SIG_DFL` over it at daemon startup, BEFORE .NET's `PosixSignalRegistration`: .NET then installs
a real handler so graceful shutdown still works, and a handler is what the children want to
inherit. Reversing that order silently restores the bug. `SIGPIPE` is left ignored; the runtime
depends on it.

This is worth knowing because every local signal looked correct while it was broken: termios
showed `isig`, `echoctl`, `intr = ^C`; the shell had a controlling terminal and its children were
in the foreground process group; and the `^C` byte reached the line discipline — it was echoed.
Interactive bash re-enables `SIGINT` for ITSELF, so the interrupt worked at an idle prompt and
only failed against a foreground child, which reads like a delivery bug and is not one. The
fastest confirmation is `grep SigIgn /proc/<daemon-pid>/status` — bit 2 set means every terminal
under that daemon has a dead Ctrl+C.

**A restart is not an exit, and the difference has to be provable.** The daemon holds every live
thing in memory (`_sessions`, `_sessionManagers`, `_reattachIndex`); what survives is the SQLite
record of which desktop held which session (`desktops.db` in the daemon's data directory, owned by
that daemon's `LayoutService` through `DesktopRpcHandler` — desktops belong to the host that runs
them; the GUI relays to each host's daemon through `DaemonDesktopBackend` and no longer keeps them
in its own `sessions.db`). Restore therefore reads records with nothing behind them, and a recorded session
missing from the live list means one of two opposite things: it exited while the GUI was away
(forget it, or dead tiles accumulate), or the daemon that owned it is gone (keep it, and say so).
`SessionServer.InstanceId` — a fresh GUID per daemon process, returned by `health` and `sm.connect`
— is what separates them; it is stamped onto each `desktop_attachments` row as
`daemon_instance_id`. Unknown on either side proves neither: the verdict is `unverified`, and the
record is kept and reported (an `unverified` interruption, whose Dismiss is what retires it).
The rule has ONE owner, `SessionReconciler.ForRecords` in the GUI backend: restore sends the
records it is verifying with its list request (`verify`) and switches on the typed verdict each
reply carries (`verdicts`; `restore-verdict.ts`). The frontend used to keep its own copy
(`daemonRestartedSince`), which resolved "unknown" the opposite way — it forgot the record.

**A new instance id is not always a new daemon's work.** A live upgrade's successor has its own
`InstanceId` and runs every terminal its donor had; it names its lineage in `predecessorInstanceIds`
(`health`, `sm.connect`, the reconcile lists). Never compare two instance ids directly: ask
`SessionReconciler.ChangeSince` (`Same` / `Upgraded` / `Restarted` / `Unknown`, over `DaemonLineage`).
Reading every new id as a restart tombstoned every pane after an upgrade, silenced their blocks
(`sm:retired` refuses the reattach) and raised the restart toast while the programs ran on. The
unlisted half of `ForRecords` deliberately still says `daemon-restarted` under a successor: what it
does not list did not move (pipes, agents), and the ledger restarts it (docs/design/live-upgrade.md §7).

Before this, restore resolved every casualty by DELETING the linkage row, so each daemon restart
silently erased the desktop's contents and they eroded to nothing — the observable symptom being
panels that return with the right labels and no live pipes. Casualties now land in the frontend
`interruptions` store, which raises a warning toast and renders a tombstone execution where the
terminal was. **Never make a failed reattach delete state**; the timeout path already had this
right ("could not VERIFY is not the same as dead") and the restart path now matches it.

**What a restart keeps is the record, never the process.** The daemon mirrors three things into
`TranscriptStore` (`<data dir>/transcripts/<kind>/<sha256(key)>.jsonl`, on the host that owns the
session — a remote session's history belongs to the remote host, the same reasoning as the
PSReadLine history file): the console timeline behind `sm.getHistory` (kind `console`, keyed by
the session manager's **index key**, because the id is minted per connect and the index key is
what a reconnecting GUI presents — and seeded ONLY when the file's `daemonInstanceId` is a
different daemon's: a manager closed or swept on this daemon leaves a file stamped with this
daemon's id, and the next connect under that key starts clean as it always did. Remote managers
key by host URI, so without that rule every new session to a host inherited the previous session's
history, error blocks included — which is how four SSH deployment E2E cases failed on a stale
`stderr-msg` block), the ACP journal's notification transcript (kind `acp`, keyed by
session id; kind `copilot` files from the retired Copilot SDK chat are kept and read only by
`copilot.transcript`), and a pipes process's ring (kind `pipes`, keyed by process id —
a `/claude` chat's JSONL; a PTY's ring is a hand-off buffer behind a screen and is not kept). On
the next `sm.connect` under the same key the new `ConsoleProcess` is seeded from the file, open
executions get an Error entry naming the restart, a System entry marks the cut, and the reply to
`sm.getHistory` carries `recovered.throughSeq` so the frontend can badge the executions that ran
before it (`Execution.recovered`). The journals read their files back at daemon start as
exited-and-`recovered` entries: `*.list` reports them, `*.attach` replays them, and the closing
`acp.attached` says `recovered: true` so the chat opens read-only over the
conversation with a standing notice instead of a "lost" toast. `/claude` has no journal, so
restore reopens a proven casualty over `process.transcript` instead. A recovered chat is not swept
by the exited TTL — that window is for a client that missed an exit by minutes — and a live chat
the TTL does sweep becomes a recovered one in place, file untouched, so `*.list` / `*.attach` find it
exactly as after a restart without one (the sweep used to delete the file ten minutes after the
agent exited, so a chat that finished while the GUI was away lost its conversation). It goes when the
user closes it (`acp.close` / `process.transcript {forget}` delete the file; nothing deletes a
legacy `copilot` file). The
user's own end of a session deletes its transcript (`sm.disconnect`: close process / shut down
desktop; `process.kill`), and **the user's own clear deletes the finished output it covers**
(`clear`, `cls`, Ctrl+L, one block's Clear → `sm.clearOutput`): from the history, the live transcript
and its archive, so no reload, reattach, restart or other window (`sm.outputCleared`) brings it back.
Only output goes: the commands stay for recall, and nothing that runs is touched. A daemon too old to
delete is asked for its mark instead, and the window leaves out what a mark covers. Those are the only
deletes. **Nothing deletes a transcript by age or size** — it is core data, and
limits are for incidental data: there is no retention window (the start-up sweep removes only
leftover `*.jsonl.tmp` rewrite files), and the abandonment sweep never deletes a transcript.

Writes go through one bounded channel and one writer task. A full queue drops append operations
and counts them without blocking a PTY read loop. Flush, reset, header, and delete operations
fail explicitly if the queue cannot accept them, and a control that then fails on disk faults its own
`DeleteAsync` and the next `FlushAsync` — a green flush means the controls before it landed. Callers
must preserve retryable state on rejection or failure (`sm.stop`, `process.kill`, `process.transcript
{forget}` await the delete);
a failed transcript read is not evidence that no transcript exists. The LIVE file is bounded
(`BEAGLE_TRANSCRIPT_FILE_BYTES`, 8 MB) because replay and attach read it whole; past that its older
half is MOVED to `<hash>.archive` beside it (appended, never truncated) — archive + live is every
line in order. The move appends and fsyncs the archive before replacing the live file (flushed temp
+ rename), so a crash between the two can duplicate a run of lines in the archive, never lose one;
an archive that cannot be written (disk full) leaves the live file untouched and the append goes in
past the cap. Readers see the live file only, except `process.transcript {includeArchive: true}`
(and `LoadAsync(…, includeArchive: true)`), which returns archive + live with `archivedChunks`.
Only a line over 4 MB (`MaxLineBytes`, a framing bound) is refused; deletes take the archive too.
File names are hashes of the key, never the key (an index key or a client-supplied id is not a path component). Switch it
off with `BEAGLE_TRANSCRIPT_DIR=off`, or point it elsewhere with a path. An in-process test daemon
(nonzero port) gets a private temp directory removed on dispose — the `SessionStore()` trap, not
repeated. Interruptions now carry `ownerProcessId`, so a docked process's card (`DockCard`) shows
the loss its pane holds: `disconnected` for a restart, `needs-input` for held-elsewhere/unverified.

**Restart is the reporter's act, offered by the marker.** A `daemon-restarted` interruption carries
`restart(sessionId)` from the reporter that knows the command, its owner process and its host —
the pane marker only renders the button. For an inline PTY it spawns the recorded command line
(`/x pwsh -NoLogo` → `pwsh`, `['-NoLogo']`) as a fresh block under the same owner, then dismisses
the tombstone. It runs in the record's `cwd`; a record without one (older rows) is never run in a
guessed directory: a claude argv that names its conversation (`--resume`/`-r`/`--session-id`/`attach
<uuid>`) is placed by the host from that conversation's own file (`procinfo.claudeSessionCwd`,
`ClaudeSessionDirectory` — UUID-only, contained in `~/.claude/projects`), and anything else
(`--continue`, a bare `claude`) makes the button "Restart in…", an editable path prefilled with the
owner shell's cwd (`restart-cwd.ts`). An automated restart passes no choice, so it still refuses. A recovered agent chat offers its restart through the shared shell's notice
(`recoveredNotice.onRestart`), and the overlay stack performs it (close, `tick`, open) because only
it can. A legacy Copilot transcript's notice offers **Start an ACP chat** instead: it opens a new
`/acp copilot` chat beside the transcript under the same owner and leaves the transcript open.

**Every resume is a resume record, and there is one path that consumes them.** A record is the
daemon's answer to "how is this brought back" (`ProgramResumeStore`, `transcripts/resume/`, keyed by
the attachment's id): an OSC 7577 report from the program itself (claude's SessionStart hook,
`bctl resume set`, nvim), or one the daemon synthesised — a `/claude` chat's
`claude … --resume <id>` built from the CLI's init line (`ClaudeInitScanner`, `ClaudeResumeArgv`, the
rule shared with bctl by `tests/fixtures/claude-resume-vectors.json`), a terminal whose argv named
its conversation, or an ACP agent's `session/new` id (kind `acp`; old kind `copilot` records from the
retired Copilot SDK chat are ignored). A program's own report beats a synthesised one. The frontend
reads them from `resumeFor` (terminals, `/claude` chats), `process:transcript`/`process:interrupted`
(`/claude`) and `acp.attached`'s `resume`, and runs them through `stores/resume-records.ts`
(`resumeFromRecord` / `resumeRecords` / `chatRestart`) — never a per-agent rule. The button says
**Resume** when a record fits and **Start over** when none does. Lifecycle, per the spec: the owner
exiting on its own clears it after `ExitGrace` (2s), unless the daemon is stopping by then
(`TranscriptStore.DaemonStopping`, set by `SaveState`/dispose — a daemon taking its children down is
the terminal ending); a daemon restart or replacement keeps it (the replacement reads the same store);
the user's close/kill and `desktop.shutdown` discard it. A daemon running elevated keeps none without
`BEAGLE_RESUME_ALLOW_ELEVATED=1`. Every resume still falls through to a fresh session when the provider
refuses (`--resume` refused → fresh CLI; `session/load` unsupported → `session/new`) — the replayed
transcript is the fallback continuity, and refusing the chat would take even that.

**A tile's command is started once, and the daemon decides it** (`TileStarts`). A tile is on its desktop before its command
starts, so a window opened in between finds it unstarted and asks too; every open window also restarts what a server update
cut off. So a spawn names what it starts: `startOf` (the tile) with `replaces` (the process the tile had when the window
decided), or `continueOf` (the terminal cut off). The daemon starts it only while that is still the tile's process; a second
request waits for the first and is given its process (`existing`; the window attaches), or how it ended (`ended`), and never
a second run. A start that failed leaves the tile unstarted, so Retry works, but a request that waited is refused rather than
tried again by itself. Never decide "nobody started this" in a window. The start is written to
`posts.db` (`tile_starts`, additive) before its process exists, under the id the process will have, and refused (`not-saved`)
when it cannot be; it is taken back when nothing started. It goes along on a live upgrade (`HandoverManifest.Starts`),
so a restarted daemon never takes a command that ran, or may have, for one that did not: it answers `ended.lostWith`, and the window brings
the tile back as any restart casualty (Restart is the user's). A spawn that names no tile (an older window) and a terminal
handed over without the list are known by the session a tile has to itself (`TileStarts.Unnamed`). Model: `tests/Statewalk/models/tile-start-race.kdl`.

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

**A Windows shell on a WSL host is a command name the daemon resolves** (`windows:pwsh`,
`WindowsShellHost`; docs/features/windows-shells.md). The name is what a tile, an attachment and a restart
keep, so every start finds the program, checks its rights and maps the folder again; never record the
resolved path. Three rules, each measured: it starts through the distro init's `/run/WSL/1_interop`, never
an inherited `WSL_INTEROP` (a program started through a `wsl.exe`'s own socket dies with that `wsl.exe`, so
closing the window killed the shell); it is refused at High integrity (interop runs programs as whoever
started the distro, and a distro started by a highest-privileges task makes every one an administrator's
with no prompt); and `WSLENV` is cut to what the daemon itself was started with, because it is the only way
a token or secret could cross.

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
every id the request carried. See `.claude/rules/correlation-ids`.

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
order is kept), stopped if running. Only `sm:completions` opts in today: a superseded completion
used to run `TabExpansion2` to the end on the session's runspace and chain, and the command typed
next waited for it (2.1s → 0.09s measured). Never list a mutating method — a cancel can land
anywhere in its handler. A handler token can now be a single request's, which is why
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
again by the snapshot that was stopped. `force: true` forgets rows without stopping (the GUI's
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
That reset names only the sessions the window has a context for, and a terminal tile has none, so on a
test instance (`BeagleTermPaths.IsTestInstance`: `e2e`, its lanes, `ci`) it then asks each daemon to end
everything it has left (`sm.resetForTests`). The daemon registers that method on a test instance only;
never widen the rule, it is what keeps a reset from ending the terminals of `default` or `dev`.

`EnsureAtLeastOneAttachedDesktop` tests **attached** desktops, not rows. Detaching the last tab
leaves rows behind by design, so a row-count test would hand the user an empty window with their
desktops sitting invisibly in the database. The active desktop is likewise never allowed to land on
a detached one, which would be active-but-not-visible.

**"The window always has a tab" is the WINDOW's promise, never a host's.** A daemon's
`LayoutService` holds only its own host's desktops, so it is built `keepsAWindowTab: false` and
makes nothing when its last one is closed or shut down (a replacement the window NAMES is still
made). It used to, and so did restore for this computer's daemon: closing "demo" or shutting down
"Desktop X" brought back a fresh "Desktop N" on that host, however many tabs other hosts had. Now
restore asks for a tab (`GetLayoutAsync(null, makeATabIfNone: true)`) only after seeing that no
host has an attached desktop, and the frontend replaces its own last tab when it goes, by its own
shutdown (`forgetDesktop`) or another client's (`remote.dropTab`).

**A reload restores the tabs other hosts own, from the hosts the backend is connected to.** The page's
boot sends `desktop:restore {}`: it cannot name the hosts that own its tabs before it has them. So the
backend adds every host it holds a live, subscribed bridge to (`IDesktopBackend.ConnectedHosts`, the
`_live` set in `DaemonDesktopBackend`, which drops a bridge on `Closed` or `Disconnected`). Before
that, a reload dropped the tab of an SSH host's desktop whenever no restored tab connected to that host.
Only live hosts are asked: listing a host that is down connects it, or waits out the list budget.

**Every desktop write is announced, and a window applies only what others did.** The daemon publishes
each write as `desktop.changed` (`DesktopChangeFeed`: a per-daemon revision minted inside the
`desktop:layout` chain, the op, the origin, the full resulting rows) to clients that sent
`desktop.subscribe`. `DaemonDesktopBackend` subscribes each bridge as a window and relays
`desktop:changed`; `desktop-sync.ts` applies it, skips its own echoes (the `originRequestId`
`sendLayoutCommand` mints), and re-lists a host on a revision gap or a new daemon instance. This is
what makes `bctl desktop` (any host, `tools/bctl/desktop.go`) show up in the window. An
edit of another host's desktop is forwarded through ONE window (`desktop.forward`), never daemon to
daemon; with no window it fails naming the owner.

**A window hears every host it is connected to, because it is connected and not because a tab is there.**
Each bridge manager raises `BridgeConnected` once a connection is usable; `DaemonDesktopBackend` follows it and
is the one subscriber. For the page, `HostLinks` publishes each such connection as a **host link**
(`host:linked` / `host:unlinked`, `host:links` for a page that loads later), and a store that mirrors a host
(posts, surfaces, reviews, checks, status items, projects, backlog, shutdown alerts, activity; and, of this computer,
what the user gave for hosts that are away) lists and subscribes on
`hostLinks.onLinked` (`host-links.svelte.ts`), never on `sm:connected`, and drops a host's rows on `onGone`.
A link's id, `host:<connection key>`, goes where a session manager's id goes in a request. It is not a session manager:
nothing is created on the host for it, it is in no list of them, and it resolves only to the connection that is up.
Following starts and reconnects nothing, and a request on a link that is gone is refused, never sent to
this computer. Whether a host is away is whether it has a link (`isAway` in `posts.svelte.ts`), not whether a session manager is on it.
These stores used to list on `sm:connected`, so a window whose tabs were all on other hosts never showed
a question asked on this computer, nor one of a connected host with no tab. Only a message about one session
(`sm:*`, jobs, ports) belongs to the session manager. Model: `window-subscription`.

**A typed desktop or terminal reference is resolved in ONE place: the daemon's `desktop.resolve`**
(`DesktopReference` in `BeagleTerm.Services/Layout`: exact id, then a process's daemon id, then a
case-insensitive name, then an id prefix of 4+). It looks at the daemon's own desktops AND the
directory windows report for other hosts together, so a name on two hosts answers `ambiguous` with
every candidate and its owner, never "this host's first". `bctl desktop` and the MCP tools
pass the raw ref, act on the resolved id (here, or forwarded naming it) and print the daemon's
answer; the window's relayed requests go through the same resolver. The directory
(`desktop.directory`) is PER WINDOW, merged by id and dropped when its window leaves (the last
window's list stays, to name an owner), the daemon filters its own ids out of it, and
`DaemonDesktopBackend` forgets rows a full listing no longer has (`ForgetUnlisted`). Each of those
was half of a duplicate desktop in `bctl desktop list`: a desktop shut down while a backend
was not subscribed stayed in its rows, and so in the directory it republished, forever.

Dock placement is the daemon's too
(`desktop.setPlacement`, `placement_json`); `dock.docked` is migrated once and kept.

**What a dock draws is the window's, and never changes where a terminal is** (`DockView`, `drawnColumns` in
`dock-columns.ts`). Columns and who sits in them are the desktop's, on its daemon. Over them a window has one view for
every desktop — minis and icons, minis only, icons only; the last two draw every docked terminal in one column — and, per
desktop, the columns closed with their ×. A closed column takes no room; the status bar counts what it holds, says when
one needs the user, and shows it all again. Choosing a view shows everything too, so a view never leaves a terminal out.
The bar over the columns is the dock's own (view, strip, hide); a column's head speaks only for that column, and with
one column on screen the bar speaks for both. The Background column takes no room while it is empty. It appears and
leaves only once its work has been there, or gone, for `BACKGROUND_SETTLE_MS`: a terminal between full screen and the
CLI flow is background work for a moment, and a column that followed every such moment reflowed the desktop. Hidden, it
is counted with the rest.

**A desktop attachment is anything a desktop displays that is not one of its processes** — an
inline PTY, an agent chat, a widget panel, an open editor or viewer overlay (the editor row also
carries the unsaved draft in its payload, so a reload hands back unsaved edits instead of
discarding them). One table (`desktop_attachments`), one model
(`DesktopAttachment`), one service pair (`LayoutService.RecordAttachment`/`ForgetAttachment`), one
message pair (`desktop:recordAttachment`/`desktop:forgetAttachment`), one wire array
(`attachments`), discriminated by `kind`. Restore partitions it once, at the top of
`restoreDesktops`; the renderer never sees a kind.

**A session attachment lives on its owner process's desktop.** Moving a process
(`LayoutService.MoveProcess`, or `AddProcess` onto another desktop — the frontend's move, tmux
`break-pane` / `join-pane`, `bctl desktop move`) carries the session kinds it owns (`pty`,
`acp`, `claude`, and a legacy `copilot`) in the same transaction; a re-record naming the old desktop follows the
owner instead; and `Load` repairs (and logs) a session row whose owner is recorded on another
desktop. A cross-host move does the same in two writes, new owner first
(`DaemonDesktopBackend.LeaveHostAsync`). Bindings (widget, editor, viewer, task, browser, panes)
are the desktop's and stay. Before this, moving a PowerShell tab that ran claude inline left the
claude row behind, and shutting down the old desktop stopped it while it was on screen elsewhere —
the layout, not `DesktopShutdown`, is what decides which desktop's work a row is.

This replaced a per-kind split — `PtySessions` + `AgentSessions`, two snapshot types, two wire
arrays, four messages of which two were already aliases of one handler — that was justified on the
grounds that restore paths differ. They do, but that is one `switch (kind)`, not a reason to
duplicate the whole pipeline per kind. The third kind is what made the arithmetic obvious.

**Not every attachment is a session.** A widget panel has no session id, no command, and no daemon
that owns it. `DesktopAttachmentKinds.IsSession` is the split: session kinds must be verified
against the daemon before restore, a widget panel has nothing to verify — it is a binding, and
re-establishing it cannot fail in a way that means "gone". That is why `command` is nullable, why
`attachment_id` replaced `session_id`, and why kind-specific state goes in `payload_json` rather
than as a column that is null for every other kind (which is how `command` and `daemon_instance_id`
got there).

**Activity state is one vocabulary, shared.** Every long-running surface answers the same five
questions about itself — connected, working, gone quiet, stuck waiting on me, idle — and each one
used to answer them differently: three agent chats with their own status strings, widget panels
with a separate stale/frozen notion. `lib/utils/activity-state.ts` owns the vocabulary
(`disconnected` / `needs-input` / `stalled` / `working` / `ready`) and the one function that
decides it; `lib/components/StateRing.svelte` renders it as a ring; `lib/stores/attention.svelte.ts`
escalates it to the desktop tab and the OS. The states are about the USER's decision ("must I do
something?"), not about protocol internals, which is why one set covers agents, widgets and
transports alike.

Priority within `resolveActivityState` is load-bearing: `disconnected` outranks everything, and
blocked-on-user outranks busy — a turn is still technically open while a permission prompt is up,
and reporting that as "working" is what let prompts sit unanswered behind a spinner. `stalled` is
measured from the last OUTPUT, never from when the request began (deadlines are on silence).

**For a terminal, `stalled` is the daemon's word, never a window's timer** (`ActivityQuiet`,
`process.activity {quiet: {since, why}}`). The window used to time `lastOutputAt`, but that value is as of
the last frame, and frames are sent on change, so a Claude whose spinner never stopped read "no output for
a while" 20 s after it said "working". Silence is the last thing asked. A working terminal is never quiet
while its agent's hooks say a tool call or subagent runs (`AgentWork`: `PreToolUse` … `PostToolUse` /
`PostToolUseFailure` by `tool_use_id`, `SubagentStart` … `SubagentStop`), a hook was heard recently, it
is suspended, its turn rests on background work, or a process under it uses CPU (the shared `/proc`
snapshot). Only then is it quiet, and it says what it checked. A command block's own silence is never a
stall. Only an agent chat, whose session lives in the page, still times itself.
`demandsAttention` takes `idleAwaitsUser` rather than assuming: an idle AGENT is waiting for your
next prompt, an idle widget panel is just a panel.

**A turn paused on its own background work is `working`, never finished.** An agent whose turn has
ended while its background agents, shells or monitors still run will be woken by each of them, so
nothing is owed by the user. The daemon decides it in one place (`ActivityClassifier.HoldForBackground`):
an idle verdict with work behind it becomes `working` with `phase: "background"` and evidence
"waiting on 2 subagents, 1 shell", which the Inbox lists under Working as "working in background" with
the calm orb, the rail never calls stalled (silence is expected), and no turn outcome is recorded
until the work ends (plus `BackgroundEndGrace`, the moment before the wake). It is a phase of
`working`, not a sixth state, because the vocabulary answers "must I act?" and the answer is the same
no. The work comes from the agent's own word first: the beagleterm plugin's Stop / SubagentStop
hooks run `bctl activity hook`, which relays Claude Code's `background_tasks` to
`process.reportActivity {background}` (token-checked: only the terminal itself may say it); a new turn
retires the report. The footer is the fallback, and its wording changes (`7 shells · ← 2 agents`
became `9 background tasks`, which matched nothing and read as finished). The process tree was rejected: Claude's
subagents run in-process and leave nothing there, and Toolhelp on Windows has no command lines. A
dev server left running keeps its row in Working, saying so — the price of never calling a paused
turn finished.

**A program's own word is OSC 7501, and its precedence is written once.** The daemon implements the
Program Status Protocol (`ProgramStatus.cs`, docs/features/program-status.md): a per-terminal record
set, kept in the session server, that is dropped on exit, at `OSC 133;A` and on RIS. `blocked` maps to
needs-input, `working` to working, and `idle`/`done`/`error` to idle. `OSC 9;4` and `OSC 1337;BeagleState=` /
`BeagleStatus=` are aliases that produce the same records. `ProgramStatusActivity` is the ONE place
that ranks records, an RPC report and the screen classifier. Never add a second place to read a
program's self-report; add an alias that maps onto the records instead.

**A record must not outlive its work.** Programs do not always close what they open: Claude Code
opens an OSC 7501 child record per background shell and subagent and never clears one, and a Claude
terminal showed "working" for days on ten long-finished shells. The record set therefore has guards
the spec does not require (docs/features/program-status.md, "Stale-state guards"): the agent under a
shell quitting drops its transient records; the Stop hook's `background_tasks`, now relayed with
ids, closes the agent's records of tasks that ended (`ProgramStatusSet.CloseEndedTasks`); and a
`working` record nobody renewed for 12h expires (`ExpireStaleWorking`; `blocked` never does). And
once the Stop hook has ended a turn with background work reported, the agent's own `working` is read
as that background (`phase: background`), not as a busy turn: it was what let a reply sit unsent
behind a spinner. A mailbox ping the agent titled itself from is never a terminal's name
(`MailboxPing.IsPingTitle`, `TerminalNaming.CleanTitle`); the name keeps the title from before it.

**A model may guess a terminal's state, but never decides it.** The optional state summarizer
(`StateSummary/`, docs/features/state-summarizer.md) asks a cheap model (`claude -p --model
claude-haiku-5-5`, the user's own CLI; a held `ANTHROPIC_API_KEY` is its credential, `--bare`) to read a
redacted screen when a terminal's own word is missing or stale, after the screen changed and went quiet,
rate-limited per terminal and per hour. The guess rides beside the verdict as `inferred` and is never
the verdict: it is sent only while nothing the program said is newer, and attention, the Inbox and
auto-continue never read it. No CLI on the host, or `BEAGLE_STATE_SUMMARIZER=off`, and it is off. Test
servers never enable it (`EnableStateSummarizer` is production-only, like the spare host).

**The agent chats are one shell, so the state lives in the shell.** `/acp` and `/claude` are two
protocols behind `AiChat.svelte` (as is the read-only legacy Copilot transcript), which owns the ring
and the attention escalation for all of them. The shared `AiChatSession` carries what the states are made of —
`isConnected`, `isProcessing`, `pendingInputRequest`, and `lastActivityAt` (advanced by
`updateStatus`, which every provider already calls on output). A provider declares only what the
session cannot express: ACP passes `needsInput` for its permission prompt. Adding another agent
gets the indicators for free; putting this in a provider instead is how the three (then `/pilot`
too) drifted apart the first time.

Attention clears when the user LOOKS, not when they answer — activating the tab, or refocusing the
window onto an already-active desktop. Nothing is raised at all when the desktop is the open tab
and the window has focus: flashing what someone is staring at is how an indicator gets trained out
of a user's attention, and it could never clear, since clearing is keyed on activating a tab that
is already active.

**Widget panels bind to the repository they were spawned from, not to whatever is focused.** Rich
git views live beside the terminals on a desktop (`widget-panels.svelte.ts` + `WidgetPanel.svelte`),
and each is identified by **(sessionManagerId, repoPath, kind)**. Both halves come from the object
that spawned it — `sm:object`'s `sessionId`, and the `RepoPath` the git PowerShell functions now
emit — so a panel keeps reporting on one working tree while the session it came from moves on.
`git status`, `cd ../web`, `git status` therefore yields two panels, not one that silently changed
meaning while keeping its title. Binding to the session's *live* cwd is the failure mode this exists
to prevent, and `GitMessageHandler` has always taken `cwd` as an explicit override for exactly this
(`GetString(payload,"cwd") ?? session?.Cwd`).

**What persists is the binding, never the contents.** A panel's data is a snapshot of a repository
that will have moved on, so restore re-derives it. The durable half of the binding is
`ownerProcessId`, not `sessionManagerId`: a session-manager id is minted per connect and means
nothing after a restart, while the process id is layout-persisted, so restore resolves the process
to whatever session it ends up with (`widgetPanelStore.bindSession`). A panel whose owner has not
reconnected comes back **frozen**, never dropped — an unresolvable binding is not proof the
repository is gone, and deleting layout state on a failed restore is what eroded desktops before.
Only kinds that can re-derive their own contents are persisted at all (`SELF_REFRESHING`):
`gitDag`/`gitBlame` need arguments the binding does not carry, so they would come back permanently
blank, which is worse than not restoring them.

**Projects are the daemon's; a path nobody described is asked about.** Each host's daemon keeps a
registry of the projects seen on it (`ProjectRegistry`, `projects.db` beside `desktops.db`,
`project.*`; SPEC §6.4): git repositories from every identity it reads, non-git folders where
something was opened (never home or a root). The window merges hosts by key — an origin merges, a
folder (`folder:<host>|<path>`) is single-system — and shows Recent from it; pins are a flag on an
entry. The Projects lens used to leave every restored tile, agent and task under "Unknown repository"
unless some shell on that host had stood in the repository, because a tile's `startRepo` lives only in
the page that spawned it and nothing ever asked; `projects.svelte.ts` now sends unresolved launch paths
to the host's `project.identify`. Tests use a temp path or `new ProjectRegistry(null)`, never the
real `projects.db`.

**A terminal in no project is not a project** (SPEC §6.6). The daemon still records non-git folders
(pins and notices need a key), but the lens lists a folder as a project only when it is PINNED; every
other terminal the daemon says is in no repository goes to ONE "Other terminals" section at the bottom,
folded by default (`rail.otherTerminalsOpen`), and an unpinned folder is not a Recent project. That rule,
and which builds/tests/CI runs belong to which project, live in `buildProjects` (`utils/rail-projects.ts`,
fed by `projects.svelte.ts`) — never in the component. Runs are info lines, bounded by `selectRunLines`
(`utils/project-runs.ts`), and come from a registry of sources (`stores/run-line-sources.svelte.ts`):
each line carries its own `open()`, label and hint, so the store and the lens name no source. Core
registers the check runs (`utils/check-run-lines.ts`, placed by their path's project key); a feature
outside core registers its own from its own code (fleet's is `components/fleet/fleet-run-lines.ts`,
placed by the one project of its repository's name) — never a `source === '…'` branch in core.

**Everything posted to the user is one record, a post, and it is the daemon's** (`PostStore`,
`posts.db`, `post.*`; SPEC §6.5). A notice and a question are the same `Post` with optional parts —
`question` (options, recommended, multiple, freeText), `surface` (a surface its emitter waited on:
`surface_ask`, a form, an interview round), `answer`, `state` (`open` / `answered` / `dismissed` /
`withdrawn`), `thread`. An agent posts with `bctl notice post` / `notice_post`; its token proves who
it is and the post records it; the project defaults to the caller's. `key` replaces, `category` and the
reserved `routing` are for routing. The window never runs a `command:` effect — it only opens
`open-file:` in the viewer — and only a window may read, dismiss, press or answer. An unread `action`
post is an Inbox "Needs you" row and raises attention.

Every answer travels ONE path, `AnswerDelivery`: a notice button, a question's choice, a surface action,
an interview round and the user's dismissal are each queued as a surface event under the post's thread
(what `surface.waitEvent` returns, so `surface_ask` and `notice wait` read the same thing) and recorded on
the open post in that thread; a reply to a plain question (`PostAsks.IsReplyable`) goes to the poster's
mailbox instead. A post that only informed is deleted on dismiss; one that asked is closed and kept as the
record (what the review archive was). `notice.*` and `surface.archiveList/Get` are the same handlers seen
the old way — `notice.list` shows only posts that are not a surface's and are in the queue — so an older
window degrades to what it knew. A newer window on an older daemon gets `unsupported` for `post:list` and
falls back to `notice:list`. `posts.db` imports `notices.db` and `reviews.db` once (read-only, one
transaction, verified, then a marker): a failed import leaves the old files live and is retried next start.
Non-asking surfaces (pins, progress, widgets, plain tables) stay in `SurfaceStore`, in memory.

**An answer is on disk before anyone is woken, and is given again until it is acknowledged.**
`AnswerDelivery.Deliver` commits the act and the answered post in one transaction
(`PostStore.SaveAnswer`, table `unheard_answers` in `posts.db`), then queues it, then wakes the waiter;
if that commit fails the user is refused (`not-saved`) and nothing is recorded. A client that sends `ack`
on `surface.waitEvent` gets an act again until it names its id there or in `surface.ack`; one that does
not (an older bctl) is taken to have it once the reply was written, and gets it again if that write
failed. The disk decides what is still unheard, which is what makes a crash and a live upgrade safe: never
answer "is it heard?" from memory. Add no table column by raising `user_version`: an older daemon then
runs in memory. Upload parts of an interview stay in memory, and a form field declared masked is written
as null (`MaskedValues`). In `tools/bctl`, read events only through `waitSurfaceEvents`, and acknowledge
after the act is handled.

**A mailbox message is on disk before its sender hears "delivered"** (`MailboxStore`, the additive `inbox` table in
`posts.db`; `ProcessMailboxes` is the view over it). What cannot be saved is refused (`not-saved`), never kept in
memory only. Rows are keyed by process id, never by pane number. Reading offers; only an ack (or, for an older
reader, the written reply) removes. "No such process" drops mail only for a process this daemon had: mail read back
from disk is held until its process arrives. Never bump `user_version` for a new table here: an older daemon would
refuse the whole file.

**What waits for an agent follows its conversation, not its process** (`ConversationFollow`, the additive
`agent_conversations` table; `docs/features/process-messaging.md`, "An agent that is closed and resumed"). Mail, unheard
answers and open questions of an ended agent go to the process that resumes its conversation. The only proof of a
conversation is the daemon's own record (`ProgramResumeStore.Save` is the one funnel): never link two processes by
anything a client says, `continueOf` included. One process holds a conversation; a second one gets nothing until it ends.
Nothing moves before `Settled` (a terminal may still arrive from another daemon) or after `Freeze`. "Its process is gone"
is no longer a reason to close a question or drop mail: ask `AwaitsResume` first. An answer being saved asks whose the
question is under `SurfaceStore`'s unheard gate, the same gate the hand-over takes.

**A post never renders among the terminals.** Mixing questions in with agent tiles confused which
terminal had asked, so a post (question or update) lives only in the post column (the desktop's notice
column), the Inbox and the rail. A terminal, chat or dock card shows only a marker ("Asks you
something", with a count) for the posts it OWNS (`from.processId`), and a click opens the column at
that post, focused. Nothing opens or takes focus on its own. The decision is one pure function,
`post-placement.ts`, over facts the daemon supplies (a post's owner, a surface's `review` mark, whether
the host keeps posts). A surface that asks (an interview, or one its emitter waits on) is routed to the
column whatever `placement` it asked for, including `panel` and `overlay`, and the interview popup and the
Inbox's open-review act redirect there. Surfaces that ask nothing keep their placement. A host from before
posts has no post to open, so its questions keep the old placement. Every card names the agent, project
and host, links to the owner, and answers go to that owner, never to the focused terminal.

**The post column sits beside the tiles or above them, decided from the area the two share** (`NoticeFrame`,
`notice-placement.ts`). Beside (right) when the tiles keep 560px next to a column of the default 460 and the area
is not taller than wide; also when it is under 520 high and at least 640 wide (too short to stack); otherwise above, at
full width. Each boundary has a 32px margin in favour of where the column is. The area is what the rail, file tree, ports
drawer and dock leave; never feed the column's own or chosen size into the rule, it would change its own input. The
move is the frame's `flex-direction` and nothing else: the same elements in the same order, so a half-typed answer, focus and the
terminals stay. Never render the column in two branches. While the handle is dragged it does not move, and the drag's end
decides again (model: `question-panel-placement`). Above, it fits its content up to 45% of the area (never capped below
260px), or takes the height the user chose, up to 70% (`noticeColumn.height`, apart from `noticeColumn.width`).

**Dropped files and folders go to the host by the transport's own means.** A drop on a directory
listing (`ObjectTable`, the `Get-ChildItem` widget) or on the terminal sends `transfer:uploadTree`
with the real OS paths WebView2 attaches to dropped items — folders included, as ONE path each; a
browser cannot give real paths for a folder's children, and it does not need to, the host walks
it. `TransferMessageHandler` resolves the session's `ISessionContext` and calls `UploadTreeAsync`;
each bridge implements `ITreeUploader` (`Pty/Transport/TreeUpload.cs`) in the way its host is
reachable: `LocalSessionBridge` copies; `WslConnection` runs a script INSIDE the distro that
translates the Windows path with the distro's own `wslpath` and then `rsync -a` (or `cp -a` when
the distro has no rsync), because the distro can read the Windows filesystem through `/mnt` and
nothing has to cross the bridge but the script; `WorkspaceConnection` streams a gzip tar of the
tree (`TarTreeStreamer`, `System.Formats.Tar`) into `tar xzf -` on the SSH connection the session
already holds — one channel, compressed, no temp files, nothing to install on Windows (rsync is
not there by default; tar is on every host this app deploys to). The handler never names a
transport and never branches on one; the listing pins its directory from its own rows (the parent
of a `Get-ChildItem` row is the listed directory), not from the session's live cwd, which may have
moved on. `transfer:started`'s payload carries both `fileName`/`filename` and
`operation`/`direction`: the store read one spelling and the handler wrote the other, so every
transfer rendered nameless until both were accepted.

**Two producers feed a git panel and they disagree.** The PowerShell object it was spawned from is
PascalCase with string file states; the `git.status` RPC it refreshes with is camelCase with ordinal
enums (`JsonRpcProtocol` camelCases and has no string enum converter). `normalizeStatusReply`
converts the second into the first — without it, staging or committing refreshed the panel into
blank fields.

**Disconnect and Close are separate panel controls, deliberately.** Disconnect freezes: the client
short-circuits, in-flight calls abort, the last data stays on screen marked stale, and Reconnect
resumes against the same binding. Close removes the panel and disposes its client. Collapsing them
would mean the only way to stop a panel querying a repository is to lose the view of it. A refresh
arriving for a frozen panel is recorded as staleness, never applied — otherwise Disconnect would
mean nothing.

Widgets never choose a session. `WidgetRenderer` keeps two loader maps: plain widgets get `data`
alone and can never acquire a binding, session-bound ones require a `GitClient` and cannot render
without one. Before this the five git widgets sent all 47 `git:*` methods with neither a session id
nor a correlation id, so every request ran against whatever session the handler defaulted to and
every reply was a broadcast any other open git widget also consumed — and they were unreachable
anyway: nothing constructed a `{type:'widget'}` output and `ObjectData.widget` was read by no one.

**Two ids named alike, meaning opposite things.** `correlationId` identifies one in-flight request
and dies with its reply. `CorrelationTuple` (`sessionId` + `executionId`) identifies the *origin* of
an unsolicited notification and has a lifetime. Do not merge them. Separately, `sessionId` and
`sessionManagerId` are genuinely confused on the wire — `git:*`, `db:*` and `file:*` call a
session-manager id `sessionId` — which is why `RequestIds.RoutingSessionId` exists: a handler that
reads one field and ignores the other silently runs a request that named its session against the
local default.

**Session construction is the daemon's slowest operation, and it is warmed, not fast.**
Almost all of it is one-time-per-process, not per-runspace. Measured cold (Windows, Debug):
~6.5s for the first `PowerShellHost` (`psbashModule=4263ms`, `inject=1050`, `setLocation=610`,
`iss=603`), ~1.7s for one built after another has completed. So `Program.WarmPowerShellInBackground`
builds a **complete throwaway host** at daemon boot, and `PowerShellWarmup` serializes host
construction so the prewarm and an early `sm.connect` cooperate instead of racing — building
concurrently costs ~4.8s and captures almost none of the benefit. Cold `sm.connect` measured
9-11s before, ~2s after. The earlier prewarm opened a bare runspace, which warmed `runspaceOpen`
(32ms of 6500) and nothing else; it measured as no improvement because it was none.
`PowerShellHost.StageLogger` prints the per-stage breakdown to the daemon log — use it rather than
guessing, since an in-test measurement of the same code reports a fraction of the real cost.

The prewarm then warms completion (`PowerShellHost.WarmCompletions`, outside the gate, Lowest
priority): the first command-name Tab in a process analyses every module on the path and overran
the engine's 2s budget (3.4s, no native completions); after it a session's first `Get-Proc` is
~65-125ms. Never "fix" that by raising `CompletionTimeoutMs` — it bounds how long Tab holds the
runspace ahead of the next command. Every connect after the first adopts a **spare host**
(`SpareHostPool`, one at most, real daemon only): built after a connect got its host and only
when no other connect is getting one (a restore burst builds exactly as before), handed out only
to an identical `SpareHostSpec` (PATH env + `defaultPsBashRc`) and an unchanged `~/.psbashrc`
fingerprint, otherwise discarded. A connect that finds it still building waits for it rather than
building fresh — it holds the gate, so a fresh build would wait for it anyway. Measured second
`sm.connect`: 1.0-1.7s → 4-9ms (`SpareHostProbe`). `BEAGLE_SPARE_HOST=off` switches it off.

**The runspace runs one pipeline, and every read is a pipeline.** Completions, `Get-ChildItem` for
the file tree, `Env:`, `Set-Location`, the `Get-Command` behind PTY routing — each is a pipeline
on the session's one runspace, and only `ExecuteAsync` took the exec gate. The dispatcher's
per-session ordering does not cover this: `sm.exec` is answered before its pipeline finishes, so
anything keyed to that session runs concurrently with it. Whenever a command was running, a read
threw *"Pipelines cannot be executed concurrently on the same runspace"* — into the running
command, into the file tree, into the next command's routing, and at startup into whatever restore
asked for first while a restored command was still running. `SessionManagerInstance.WithRunspace`
now takes the gate for every read: a short wait (2s), then `RunspaceBusyException`, which handlers
answer as *"The session is busy running a command"* rather than the runspace's own error. Two
cases are different on purpose: a client-supplied `cwd` is applied INSIDE the command's own turn
(`ExecuteAsync(syncCwd:)`), never by the caller before queueing; and `ResolveCommandForPty` WAITS
for the running command (30s) rather than reporting busy, because the caller is about to queue the
next command anyway and "busy" would leave it unroutable. The PS version is read once at
construction; `GetEnvironmentInfo` never touches the runspace again (`sm.connect`'s reattach reply
asked for it against a busy runspace on every reload that landed mid-command). The working directory is read after
every command however it ended, without a pipeline on a local runspace; a read that fails is logged and
read again before the next answer (`_cwdUnread`), never taken for "it did not move". `ps.cancel` names
its execution: an unnamed one that arrived late ended the NEXT command with a bare -1. Pinned by
`RunspaceBusyTests` (Integration category, `tman test`).

**A command that asks is answered in its block, by the window that ran it, and by nobody else.** The
session runspace runs under `BeagleHost` (`PowerShell/Prompts`), not PowerShell's `DefaultHost`, whose
null UI made `Read-Host`, `Get-Credential`, `-Confirm`, `PromptForChoice` and a missing mandatory
parameter fail with "the host program or the command type does not support user interaction". Each
command's turn installs its answerer (`PowerShellHost.ExecuteAsync(prompts:)`, under the turn's own
token, removed when the turn ends), so a prompt happens inside the command's turn on the exec gate
and a later pipeline (a completion, a read) can never be answered by it. The daemon's
`ConsolePromptBroker` is that answerer for an `sm.exec` that said `prompts: true` (the GUI always
does): `sm.promptOpened` → the block draws it (`ConsolePrompt.svelte`) → `sm.promptAnswer`, which is
UNORDERED (the command holds its manager's chain while it waits — ordered, the answer would wait for
itself) and accepted only from the manager's owner. Esc/Ctrl+C and silence for the person's budget
(`BEAGLE_CONSOLE_PROMPT_TIMEOUT`, 10 min) stop the command through the cancel path with a reason
(`SmExecutionRecord.CancelReason`). Everything else — `ps.execute` (MCP `powershell_exec`,
`bctl exec`), an older GUI, a runspace host — has no answerer and fails AT ONCE with
`BeagleHostUserInterface.NoAnswererMessage`: never leave an automated caller waiting on a question
nobody can see. A masked field's value exists only on its way to the host's `SecureString`: the
timeline, the transcript, `sm.promptClosed` and the page all say `[hidden input]`. A prompt left 15s
also becomes a host notice ("answer it on the desktop"), which is how a paired phone hears of it;
the phone cannot answer it. The host's `Write*` are no-ops (the streams carry output) and it has no
RawUI, exactly as before.

**A Windows script's `curl.exe` runs curl on Linux/macOS** (`NativeExeAliases`, a not-found lookup
action installed last): only for an allowlisted bare name that resolves to a native program —
`find.exe`/`sort.exe`/`timeout.exe` are different programs under the same bare name, and must stay
"not found". For curl, an exact `NUL` after `-o`/`--output` is `/dev/null`. PTY routing does the same
rewrite (`CommandAliasResolver.ExeAliasLine`).

**WebSocket sends.** `WebSocketTransport` serializes per-client through a **bounded outbound
`Channel<string>` drained by one writer task** — the only caller of `SendAsync`. `Send()`
enqueues without blocking. This supersedes an earlier `SemaphoreSlim` approach; do not
reintroduce it. The CLR allows one outstanding `SendAsync` per socket, and racing it
silently drops messages (classically `ps.complete`).

**PowerShell.** `PSHOME` must be set to `AppContext.BaseDirectory` before any SDK call. No
`PublishSingleFile` (`PSSnapInReader` needs `Assembly.Location`).

**What the hosted SDK writes to syslog has one owner: `PowerShellLogging`** (`BeagleTerm.Core/PowerShell`), applied
right after PSHOME by every process that hosts PowerShell (GUI, daemon, `--ps-host`). PowerShell reads its logging
settings only from `powershell.config.json` in the directory System.Management.Automation.dll was loaded from —
the app directory in a published build, `runtimes/<os>/lib/<tfm>/` in a portable one (dev backend, test host), never
the machine pwsh's — and on Linux/macOS, with no setting, it logs every script block it judges suspicious (Add-Type,
Marshal, reflection) to syslog at Warning, the block's text included: the user's commands in the system journal, and
2.4 GB a day on a CI runner from the test host alone. The rule: **Windows** writes nothing (those settings are Unix-only,
and Group Policy's ScriptBlockLogging outranks the file anyway, so an admin's policy is honoured as it always was);
**Linux/macOS** copies `LogLevel` and `PowerShellPolicies.ScriptBlockLogging` from the system `powershell.config.json`
of an installed pwsh (the one on PATH, then `/opt/microsoft/powershell/*`, `/usr/local/microsoft/powershell/*`) when an
admin set either, and otherwise writes `LogLevel: Error`. Script-block logging is a security-audit channel: the rule
replaces PowerShell's default, never a choice someone made, so a file beside the app that sets logging without the
`BeagleTerm.Logging` marker is left alone. **The quiet file is shipped, not only written:** every package carries it
beside the SDK (`BeagleTerm.Core/PowerShell/PowerShellLogging.props`, imported by the GUI and the session server, so every
publish path and both remote payloads have it; `verify-package.ps1` fails one without it), with exactly the text the rule
decides, so a normal start writes nothing. The startup write is left for a machine whose admin configured logging, never
inside a signed macOS `.app` bundle (a file written there breaks the seal), and a read-only install keeps the shipped
file. The test project ships its own `powershell.config.json` (always Error).
Diagnose with `journalctl -t powershell`, and the `PowerShellLogging` line in the daemon or GUI log.

**A bash-mode command line is transpiled whenever it parses as bash, and the transpiler flattens
to text in front of anything it does not implement.** `ls /tmp | Select-Object -First 3` came back
from `BashTranspiler` as `Invoke-BashLs /tmp | ForEach-Object { Get-BashText $_ } | Select-Object
-First 3` — three plain lines — while `ls /tmp | Where-Object { $true }` (a script block is not
valid bash, so it is never transpiled) kept the rich table. `PowerShellHost.TranspileBashStatic`
is the one place a transpilation is accepted, and `KeepObjectsForObjectCmdlets` removes that
flattening in front of cmdlets that shape objects (`*-Object`, `Format-*`, `ConvertTo-*`,
`Export-*`, `Get-Member`, `Out-GridView`); text readers (`Select-String`, `Out-File`) keep it.
When an `ls`/`grep`/`ps` pipeline renders as text, print what the transpiler made of it before
looking anywhere else:
`[PsBash.Core.Transpiler.BashTranspiler]::Transpile('...')` after `Add-Type` on the two
`PsBash.*.dll` beside the backend.

A transpilation counts as bash when it runs a ps-bash builtin (`Invoke-Bash*`,
`[PsBash.Cmdlets.BashVariableStore]` / `BashShellState`, `Enter-BashNativeStdin`) or the line starts
with `NAME=value`. Word-expansion helpers alone (`Resolve-BashCommand`, `ConvertTo-BashGlob`) are
what a PowerShell line that parses as bash produces, and do not count; nor does a lone `cd`'s
`[PsBash.Cmdlets.BashRuntime]`, which must reach the session's own (smart) `cd`. Builtins the transpiler implements inline (`export`,
`readonly`, `declare`, `(exit N)`) name no `Invoke-Bash`, so they were refused and ran as text.
Routing has the matching rule: Get-Command finds no `export`, so a bash builtin
(`CommandAliasResolver.IsShellBuiltin`, ps-bash's own list) or an assignment-only line
(`IsAssignmentOnly`) runs in the session and is never handed to a terminal as a program.

**No private infrastructure names in the tree.** This repository is public: a machine name, a
tailnet address, a personal mailbox or a client project in a comment, doc or test fixture is
published. Use the aliases (`basehub`, `basebox`, `buildhostN`, `100.64.0.x`, `/home/dev`) or
neutral examples. `tools/lint/check-private-names.{sh,ps1}` (CI: `private-names-lint.yml`, every
change, no paths filter) fails on the names in `tools/lint/private-names.txt`, which stores them as
SHA-256 so the list does not publish them; add one with `--hash 'name'`. It matches a name inside
`user@name:22`, `name.ts.net`, `name-2` and a path pair like `home/name`.

## Security requirements

These are load-bearing, not style. The daemon runs with the connecting user's uid and is
reachable over SSH-forwarded sockets, so an authenticated client is the threat model.

1. **Contain paths at capability boundaries.** `GitRpcHandler.ResolveContainedChild` +
   `EnsureHandleRemainsContained` is the reference implementation: per-segment reparse-point
   checks *plus* a post-open `GetFinalPathNameByHandle` check to close the TOCTOU. Copy that
   shape for any new file-touching capability.
   **`FileRpcHandler.ResolveRemotePath` is not containment and never can be** — the file tree
   and viewer browse the whole host by design, so `file.*` is an arbitrary-filesystem capability
   bounded by the daemon's uid. It rejects `..`, and it *does* contain a **relative** path to the
   session cwd (normalize, then re-check against the root), but an absolute path is normalized
   and allowed. Anything that needs real containment resolves through `ResolveContainedChild`.
2. **Validate bounds before allocating.** Every `file.*` path caps at `FileRpcHandler.MaxFileBytes`
   (50 MB) — read, write, and serve alike, so no one path is the cheap way in. `file.read` takes
   an optional `maxBytes` that truncates *on the host* (it only narrows the cap, never widens it)
   and reports the file's real byte length alongside a `truncated` flag; callers must not read a
   file to infer its size — use `file.stat`. `ServerClient.ReadLineAsync` frames lines by hand and
   bounds the accumulation at `MaxFrameChars`, because `StreamReader.ReadLineAsync` would let a
   newline-less frame grow until the daemon OOMs and takes every live PTY session with it.
3. **Never leak internals in errors.** Public RPC errors are allowlisted (`RpcErrorScrub` in the
   daemon); the GUI dispatcher's catch-all replies with `ErrorSanitizer.ForClient(ex)` and logs
   the exception. Handlers that catch their own exceptions must do the same — reply with an
   allowlisted message via `ReplyError`, never `ex.Message` — and must echo the request's ids
   (`RequestIds.From(payload)`), or the frontend sees a silence timeout instead of the error.
4. **Never touch user/system SSH files.** Test fixtures write only to
   `tests/playwright/.ssh-test-state/`; the app is pointed there via
   `BEAGLETERM_SSH_KNOWN_HOSTS` (`SshPtyTransport.ApplyIsolatedKnownHosts`).
5. **A project referenced by the SessionServer must declare its RIDs.** With
   `RestorePackagesWithLockFile=true`, NuGet writes one lockfile section per *(framework, RID)*
   it restored for. A library that declares no `RuntimeIdentifiers` gets restored for its
   framework alone on a plain `dotnet build`, so the restore rewrites its lockfile **without**
   the `net10.0/<rid>` sections — silently deleting what remote self-contained deploy needs,
   while every Windows build stays green.
   `BeagleTerm.Capabilities`, `.Core`, `.Services` and `third_party/XTerm.NET` therefore declare
   `<RuntimeIdentifiers>win-x64;linux-x64;osx-x64;osx-arm64</RuntimeIdentifiers>`, matching
   `BeagleTerm.SessionServer`. **Keep the five lists in step**: a RID the server publishes but a
   dependency omits reintroduces the trap for that platform. `win-x64` was that RID for a while —
   the server is published for it as the Windows app's local daemon, so every `tman publish-win`
   added a `net10.0/win-x64` section that the next plain restore removed again.
   This replaced a standing "git checkout those lockfiles after any restore" workaround. If you
   ever see a diff deleting `net10.0/<rid>` sections, a `RuntimeIdentifiers` line has gone
   missing — do not re-add the workaround.
   **Do not restore with `-r <rid>` to "fix" a lockfile.** That narrows the restore to one RID and
   strips the other two, which is the same damage in a new shape — it was the old workaround's
   companion habit and it now causes the problem it used to paper over. A plain
   `dotnet restore BeagleTerm.sln` produces every declared RID.
   Still watch for plain **version drift** (`7.5.9` → `7.5.10`): a restore picks up newer patch
   versions, it is not your change, and it does not belong in a feature diff.
6. **A caller is who its token proves, never who it says it is.** Each terminal is spawned with
   `BEAGLE_PROCESS_TOKEN` (`ProcessTokens`, revoked when the process goes); `bctl` sends it
   as `callerToken` on `msg.*`, `surface.*`, `process.*`, `pane.*` and `operation.*`, only to the
   daemon its terminal runs under. The daemon maps it to a process id (`CallerIdentity.Self`): a
   claimed `as` / `from` / `caller` naming another process is `not-you`, a claim with no token is
   `no-identity` — an old client acts as no process, never the one it names. Tokens are secrets
   like the socket key: never log, print or echo them. A program may still print its own, so every live
   token is redacted out of output by ONE redaction (`ProcessTokens.Redaction.cs`), applied where output enters the
   daemon (`SecretRedactor` for a PTY/pipe stream, `SecretText` for a runspace's) and where `PtyScreen`
   reads screen rows out. A new path that sends output or screen text out of the daemon reads it from
   one of those, never from raw bytes. The GUI declares itself the user's window
   (`window: true` on `surface.list` / `desktop.subscribe`; refused once a connection presented a
   token); only a window may act for any terminal, press a surface's actions, or close `by:"user"`.
   **Force is not a bypass of the user.** A process the window holds is user-held: a non-window
   caller's refusal carries `heldBy:"user"` and no client id, and `force:"user"` (or the window's
   id) posts an Allow/Deny question on that terminal (`UserConsent`, 60s, grant remembered per
   caller/process/holder) and proceeds only on Allow — deny, dismiss or silence refuse
   (`user-declined` / `user-no-answer`). Terminals of the same pane session or a proven report-to
   link (`IsRelated`) may type into each other without asking. Force-by-holder-id between AGENTS is
   kept on purpose: it is an agent-to-agent handover, and both sides are tools. A gone owner's
   pinned surfaces may be closed by anyone and are bounded (`SurfaceStore.MaxEnded` 64, `EndedTtl`
   24h, removals logged); the rail lists them under "Ended". Limits, stated: the token is in the
   process environment, so a same-uid reader of `/proc/<pid>/environ` can take it, and the window
   claim itself is unverified — the threat this closes is one terminal's agent naming another, not
   a hostile process of the same user.
   **An `/acp` chat is a caller too.** It has no terminal, but BeagleTerm's MCP server acts for it
   (docs/features/acp-mcp-servers.md), so `AgentChatCallers` mints a token for `acp-<sessionId>`. The
   prefix is load-bearing: `ProcessTokens.Issue` is idempotent per id, so a client-chosen session id
   equal to a terminal's would otherwise be handed that terminal's token. The token goes only into the
   `beagleterm` server's entry in `session/new` and is revoked when the chat ends. Never log
   `mcpServers` values; `AcpMcpServers.Describe` names servers only.

Verify: `pwsh scripts/verify-current-source-security.ps1` (clean NuGet root, lockfile
snapshots, runs the Git/process-runner security suites).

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

## Gotchas

- Running app/daemon lock Debug DLLs (MSB3021/27) → `tman unlock`. Routing work through
  tman in the first place prevents the accumulation that causes this.
- Restarting the dev server does **not** reload the session server → `tman stop-daemon`
  (`--stop-local` is a SessionServer mode; running it on BeagleTerm.exe launches the GUI).
  It asks the daemon to stop gracefully first (`server.shutdown`: SaveState, then a
  `server.shuttingDown` notification to every attached client) and kills only after a grace
  period. It stops the CURRENT instance only; `--all-instances` (what the `stop-daemon` alias
  passes) crosses namespaces, so it also reaps an E2E instance's daemon.
- `ExecuteAsync_AddsToHistory` is excluded from the gate filter by name (`.tman.kdl`), which is
  why it never appears in `failures.jsonl`. It takes a temp `historyFilePath`, and the daemon
  honours `BEAGLE_HISTORY_FILE` (`PowerShellHost.HistoryFileOverrideEnvVar`); run it with
  `tman testf "FullyQualifiedName~ExecuteAsync_AddsToHistory"` before assuming it still fails.
- **The GUI takes a hidden console at startup on purpose** (`HiddenConsole.ClaimHidden`, first
  statement in `Main`). Creating a local PTY allocates a classic console host in-process — a
  `conhost.exe 0x4` appears alongside the pseudoconsole's own
  `conhost.exe --headless --width .. --height ..`. The daemon does this too and never flashes,
  because `LocalSessionBridge` starts it with `CreateNoWindow = true` and a console allocated
  under that flag is born hidden; an Explorer-launched GUI has no such flag, so the same
  allocation produced a visible `ConsoleWindowClass` window (measured 895x518, visible 38ms,
  ~17s in). Claiming it first makes the later allocation a no-op. `AllocConsole` **replaces the
  process's std handles**, so the original ones are saved and restored — without that, a
  supervisor capturing the dev backend's stdout loses it and a healthy process looks dead.
  If a console already exists (terminal launch, `dotnet run`) it is left alone: it is the user's.
  A ZERO original handle (every Explorer launch) is restored as zero too, so `Console.Out` is a
  null stream: nothing in the GUI may write to the hidden console. It used to be left as stdout,
  Photino logged every web message to it from the UI thread, and that hidden conhost burned 3x
  the daemon's CPU while each write could stall the window ("Not Responding") under memory
  pressure. Photino's own logging is off for the same reason (`BEAGLE_PHOTINO_LOG_VERBOSITY`
  turns it back on for debugging; `PhotinoLogging`).
- Frontend bundle >500KB Vite warning is pre-existing, from two chunks: `main` (~1.0 MB — app
  code plus xterm, kept eager because PTY blocks restore at startup) and the lazy `FileEditor`
  chunk (~0.8 MB of CodeMirror). CodeMirror, marked + KaTeX + DOMPurify, and `yaml` load through
  `import()` only (`lazy-components.ts`, `markdown-renderer.svelte.ts`); main was 2.3 MB when
  they were static. `startup-bundle.test.ts` fails on a static import that would pull one back.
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
- **The GUI's debug log is per instance.** `debug-<stamp>-<pid>.log` lives in `%APPDATA%\BeagleTerm`
  for the installed app (`default`) and in `%APPDATA%\BeagleTerm\instances\<name>` for a named one —
  `instances\dev` for the dev backend, `instances\e2e` for E2E (tman's own backend log stays 0 bytes).
  Test hosts never write either: the test assembly points `BEAGLE_DEBUG_LOG_DIR` (and the daemon's
  `BEAGLE_SERVER_LOG`) into a directory of each host's own under its run temp root (`TestTemp`) from a
  module initializer, so hosts running side by side never prune or share each other's logs. The daemon's log is separate
  (`~/.beagle-term/server[-<instance>].log` on the host that runs it).
  Grep it for `[UiProbe]` before guessing at a "Not Responding" report or a memory complaint
  (`UiResponsivenessProbe`): a stalled UI thread is logged while it lasts and again with its length,
  with the outbound backlog and memory at that moment, and a `memory:` line every 15 minutes splits
  private bytes into GC heap per generation, committed-but-free GC memory, and the native rest.
- **An older server that can be upgraded with nothing cut off is not asked about.** The GUI attaches,
  asks the daemon's live preview, and upgrades live-only with a status on the host tag and no message;
  anything cut off (pipes `/claude`, a running command, an agent chat, something busy) is the
  `UpgradeImpact` question. The rule is `LiveUpgradePolicy` only; a refused live swap keeps the old
  server and asks, never restarts. `BEAGLE_UPGRADE_ASK=always` asks every time (docs/design/live-upgrade.md §5.1b).
- **A replace-the-server question nobody answered is not a decline.** `IServerReplacementConfirmer.AskReplaceAsync`
  says who decided (`Approved` / `Declined` / `Unanswered`); a connection that kept an older daemon
  records `OlderServer`, its manager raises `OlderServerAttached` after `Connected`
  (`connection:olderServerAttached`), and the tab shows "Replace now" (`connection:replaceServer` →
  `ReplaceOlderServer`, a replacement connect with the version question approved for that one
  connect). The log says "Nobody answered…" for a timeout and "declined by user" only for a click.
- **No unit test may import `@xterm/xterm`.** It was true of exactly one test
  (`pty-setup.test.ts`, for a pure geometry function), and that one file deadlocked
  `tman vitest` — two workers at zero CPU, no output, killed at the 10m cap — while passing
  in isolation. Vitest had to optimize the emulator plus four addons for a single late file.
  The math now lives in `pty-shrink.ts` with `pty-setup.ts` re-exporting it; collect for that
  file went 8.97s → 0.32s and the suite 10m+ → 45s. If a pure helper needs testing, split it
  out rather than importing the module that drags in the terminal.
- **Vitest runs on `vmThreads`, four workers** (`vite.config.ts`): a VM context per file keeps
  store singletons per-file (`isolate: false` breaks ~20 files) while reusing the worker and its
  environment, ~26s → ~17s. It peaks near 2GB instead of 1.1GB; that is the trade. The reused
  worker also means **a timer a file leaves pending fires during the NEXT file**: a `request()`
  deadline from a file whose `messages` mock lacked `discardQueued` threw seven unhandled errors
  attributed to `file-editor.test.ts`, every test green and the run exit 1. Read "This error
  originated in X" as "X was running", not "X is at fault"; a `messages` mock must carry every
  export `rpc.ts` calls (`send`, `on`, `onConnectionChange`, `discardQueued`) if the code under
  test can reach `rpc.ts`.
