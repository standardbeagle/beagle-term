---
paths:
  - "scripts/*e2e*"
  - "scripts/start-*"
  - "tests/playwright/*.ts"
  - "src/BeagleTerm/App/DevServerToken.cs"
  - "src/BeagleTerm.Frontend/src/dev-server/*.ts"
---

# Running E2E and the dev servers

```bash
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
`BEAGLE_E2E_SPECS='wsl-*,stale-*'` runs a supervised subset; `BEAGLE_E2E_TIER=windows|linux` keeps only that tier (each
spec's first line says which it is in).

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

**The WSL specs drive a dedicated distro, `beagle-e2e`.** They used to run against the machine's
default distro — a developer's working one — and four of them reset the host by killing every
session daemon in it (`wsl-bootstrap`, the WSL half of `stale-binary-upgrade`, one test each in
`connections` and `wsl-pty`), so they were held back by hand and the cold-bootstrap and redeploy
paths went unexercised on most runs. `tman e2e-distro` (`scripts/setup-e2e-wsl-distro.ps1`)
builds the distro from `docker export ubuntu:24.04`, provisions pwsh and the .NET 10
**SDK** (the deploy probe asks `dotnet --list-runtimes` for `Microsoft.NETCore.App 10.x`, never
`dotnet --version`; without that runtime every connect silently takes the SC path), and proves its daemon socket directory is not
visible from any other running distro. `run-e2e.ps1` sets `BEAGLE_E2E_WSL_DISTRO` when the
distro exists; `getDefaultWslDistro()` and every `wsl` probe honour it (`wslCommand()` — a bare
`wsl <cmd>` runs in the default distro no matter what the spec connects to). The four are
tagged `@destructive` and guarded by `destructiveWslAllowed()`, in `beforeAll` too, since
that is where two of them do their killing: without the dedicated distro they **skip with a
reason**, and `BEAGLE_E2E_DESTRUCTIVE=1` is the deliberate override. Docker stays in the default
distro; `BEAGLE_E2E_WSL_DISTRO=default` opts a run back onto it.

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
