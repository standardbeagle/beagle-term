---
paths:
  - "tests/BeagleTerm.Tests/**/*.cs"
  - "scripts/run-tests.ps1"
  - "scripts/run-temp.ps1"
  - "scripts/test-timings.ps1"
  - "scripts/state-docs.ps1"
  - "tests/Statewalk/**"
---

# .NET tests and the gate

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
models`; `tests/Statewalk/README.md`), and its page in `docs/states/` is generated from it with `tman state-docs`. An application
model that nothing drives fails that tier: `known-undriven` in `testwalk.kdl` lists the old ones and takes no new line. `kind="concept"` is only for a design with no code yet. Never
edit a page or describe the same states by hand elsewhere: link the page. `StateDocsTests` (gate) fails when they differ.

**A hang is a named failure, never a silent run.** The full suite used to hang intermittently until
tman's cap killed it at 15m, and that left NOTHING: the record is written after `dotnet` returns,
tman kills only the pwsh wrapper, and the orphaned testhost ran on. Three layers now, innermost
first: `--blame-hang` (4m of inactivity, `BEAGLE_TEST_HANG_TIMEOUT`) kills the host and the tests in
flight are recorded from blame's sequence file; the wrapper's own watchdog (25m,
`BEAGLE_TEST_WATCHDOG`) kills the whole process tree and records the run; and a
`runs/<runId>.running.json` sentinel lets the NEXT invocation record a run killed from outside.
tman's cap (28m) is deliberately above the watchdog — whichever layer fires must be one that can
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

- `ExecuteAsync_AddsToHistory` is excluded from the gate filter by name (`.tman.kdl`), which is
  why it never appears in `failures.jsonl`. It takes a temp `historyFilePath`, and the daemon
  honours `BEAGLE_HISTORY_FILE` (`PowerShellHost.HistoryFileOverrideEnvVar`); run it with
  `tman testf "FullyQualifiedName~ExecuteAsync_AddsToHistory"` before assuming it still fails.
