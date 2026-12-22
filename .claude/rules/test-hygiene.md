# Test hygiene — structural guard against flakes

Enforced by `tests/BeagleTerm.Tests/Hygiene/TestHygieneInvariantTests.cs` (fast gate), one `[Fact]`
per rule. It scans `tests/BeagleTerm.Tests/**/*.cs` with comments and string literals stripped.

## Why

xUnit runs test collections in parallel (`xunit.runner.json`). A class with no `[Collection]` is
its own collection; a `[Collection("X")]` with no `[CollectionDefinition("X")]` is an *implicit*
collection — serial with itself, parallel with everything else. Only a collection defined with
`DisableParallelization = true` runs alone (xUnit runs those after every parallel collection, one
at a time). Under full-suite load the thread pool stalls 8-20s.

Every rule below is a flake this suite has actually had: `SocketPathBuilderTests` deleted the
`XDG_RUNTIME_DIR` it had pointed the whole process at, inside an undefined collection, and
`TerminalSocketTests` / `EventBridgeDisposeTests` failed on it; `ConnectionTimeoutTests` asserted
"< 2.5s" and measured 13.7s.

## Rules

- **R1** A class that calls `Environment.SetEnvironmentVariable` must be in a
  `DisableParallelization` collection (`ProcessEnvironment` is the generic one). A helper class
  that sets variables passes the requirement to every test class that uses it. Exempt: inside a
  `[ModuleInitializer]` (runs once, before any test).
- **R2** Every `[Collection("X")]` has a `[CollectionDefinition("X", ...)]`.
- **R3** An elapsed-time UPPER bound in an assertion (`sw.Elapsed < x`, `x > elapsed`,
  `Assert.InRange(elapsed, ...)`) must run in a serial collection (`TimingSensitive`, or any
  `DisableParallelization` one). Better: assert a lower bound plus an outcome only the mechanism
  under test can produce (see `ConnectionTimeoutTests.Bootstrap_ThatNeverCompletes`).
- **R4** An awaited `ReadLineAsync()`, a `WaitForExit()`, or a statement that is exactly
  `await x.Task;` carries a bound on the same statement (`.WaitAsync(timeout)`), or uses a
  token/timeout overload. A missed message must fail the test, not hang the run.
- **R5** A class touching `WorkspaceConnectionManager.Default` / `WslConnectionManager.Default` is in
  a serial collection (`ConnectionManagerSingleton`), or uses a private manager.
- **R6** `SqliteConnection.ClearAllPools()` only in a serial collection. It clears every pool in
  the process, and a pool `Clear()` that lands while another thread activates a pooled connection
  disposes its native handle (Microsoft.Data.Sqlite marks it active before it records the owner, so
  it reads as leaked): that test's `Open()` succeeds and its first command throws
  `ObjectDisposedException: 'SQLitePCL.sqlite3'` (`AttachmentTests`, once). Open test connections
  with `Pooling=False` instead — closing one releases the file. `SessionStore` is unpooled.
- **R7** No test constructs `SessionStore()`, `SessionRegistry()` or `SessionServer()` with no
  arguments: each opens the developer's real files, and the stores migrate them (the daemon ctor
  opens `desktops.db`). Use `TempStore.Create()`, a path overload, or
  `SessionServer.CreateIsolatedForTests()`. Do not allowlist it. The same rule holds the control socket's
  discovery file (`control.json` in the state directory): a `ServiceContainer` that makes a control socket, a
  `ControlSocket` and every `ControlSocketInfo` call pass `paths:` (`Helpers/PrivatePaths`), or the container
  says `controlSocket: false`.

- **R8** No short literal limit in a wait or an assertion. A literal `TimeSpan` under the hang bound
  (or a bare millisecond count passed to `Wait`/`WaitForExit`/`SpinUntil`), in a statement that waits
  or asserts, or in a `TimeSpan …Bound/Timeout/Deadline/Wait… = TimeSpan.From…` field, fails the rule.
  Exempt: a statement that also calls `PerfBudget`, and short waits that prove something did NOT
  happen (`Assert.False(...)`, `Assert.ThrowsAsync<TimeoutException/OperationCanceledException>`,
  `Task.WhenAny`) or a best-effort cleanup wait (`try { await x.WaitAsync(…); } catch { }`): a slow
  machine makes those pass, never fail.

- **R9** No fixed name under the system temp directory: `Path.Combine(Path.GetTempPath(), "name"…)`
  with a bare literal is the same path in every run on the machine, and so is a literal `"/tmp/name"` the
  test writes or creates (directly, or through the variable that holds it). A run's temp state goes in the
  run's own root under a random name — `TestTemp.CreateSubdirectory("bt-x-")` / `TestTemp.NewPath("bt-x-")`
  (the root goes when the run ends) — never a random child of a fixed shared parent, and it is removed
  when the test is done. Test daemons' state roots follow `TestTemp.Root` too
  (`SessionServer.TestStateRootParent`). Every test daemon used to sit under `$TMPDIR/beagleterm-test-daemon/`;
  whatever a run failed to remove stayed there for good, and a CI runner's RAM-backed `/tmp` held 2430
  leaked roots (1.3 GB) after two days. A path that is only a string and is never created may be
  allowlisted as such.
- **R10** Every in-process daemon a test makes (`new SessionServer(seed)`,
  `SessionServer.CreateIsolatedForTests()`, `IsolatedDaemon.Create()`) is disposed in that file —
  `await using`, or `.DisposeAsync()` — or handed on (an argument, a return, an assignment) to what owns it. Its state
  root goes only with its `DisposeAsync`.

xUnit allows one `[Collection]` per class; any serial collection satisfies R1/R3/R5/R6.

## Time limits: one hang bound, budgets that report, clocks the test controls

A test fails because the mechanism is wrong, never because the machine was slow. Three tools:

- **Waiting for an outcome** — `TestTimeouts.Hang` (2 minutes, `Helpers/TestTimeouts.cs`;
  `TestTimeouts.HangToken()` for token APIs). It is there so a missed message fails instead of hanging
  the run (R4), and it is far above anything a healthy run takes on the most loaded runner. Never a
  tight per-test number.
- **A duration worth watching** — `PerfBudget.Check(name, elapsed, budget)` (`Helpers/PerfBudget.cs`;
  vitest: `perfBudget(...)` in `src/BeagleTerm.Frontend/src/test-setup/perf-budget.ts`). The number
  a test used to assert is kept as its budget; the test passes on its outcome alone. An overrun is
  appended to `test-results/perf-budgets.jsonl` (test, budget, measured, commit, run id, machine, CPU
  count, load) and shown as a GitHub `::warning::` in CI. One overrun is usually a loaded machine;
  the same budget exceeded on several runs and machines is an optimization target. `tman budgets`
  (also the last section of `tman timings`) ranks them that way.
- **A test about time** — drive the clock: `FakeTimeProvider`, `Helpers/CompressedTimeProvider`, or
  the production code's test override (`BackoffTime`, `OverrideBusyTimeoutForTests`, …). A production
  deadline the test can only reach on the real clock gets an internal, test-settable `TimeProvider`.

**Slow code or a busy machine?** `scripts/run-tests.ps1` (and the CI test jobs) run
`scripts/test-resources.ps1` beside every run: every 5s it writes the machine's CPU split into the
run's own process tree and everything else (`foreignCpuPct`, the top foreign processes), memory,
load or processor queue, and — through the optional fleet side, `scripts/test-resources-fleet.ps1` —
what the scheduler had booked beside the run (BeagleTerm's `bctl fleet top`, else the host's
`tman queue`). The samples land in `test-results/runs/<runId>.resources.jsonl` and are kept while
an overrun or failure of that run needs them. `perf-budgets.ps1` classifies each overrun at its
nearest sample: `overloaded` (foreign CPU >= 25%, memory under 10%, other runs admitted, or
unattributed load >= a quarter of the cores), `clean` (none of that, and a scheduler vouched for the
moment), or `unknown` (no samples, or no scheduler: local sampling alone never says clean). Only
clean overruns rank as signals. `tman budget-check [-Filter x]` reruns the rest alone —
`tman run --exclusive`, so the scheduler admits nothing beside it — with sampling, and appends
`confirmed` / `cleared` / `inconclusive` to `test-results/perf-budget-checks.jsonl`. It is manual:
CI never reruns anything on an overrun.

R3 (an upper bound outside a serial collection) predates this; prefer `PerfBudget` to a serial
collection for any new elapsed-time check.

## Allowlist

`tools/lint/test-hygiene-allowlist.txt`, one entry per line: `<rule>::<relpath>::<text>  # rationale`.
`<text>` is `class <Name>` for R1/R2/R5/R6 and the normalized offending statement for R3/R4 — never a
line number. A failing rule prints the exact keys to paste. Entries are debt: the rationale says
why it is safe *today* (`debt: ...`). An entry that no longer matches fails its rule — delete it
when you fix the code, so the list only shrinks. Fix R1/R2 for real; do not allowlist them.

## Finding flakes

`tman flakes` (`scripts/flake-report.ps1`) joins `test-results/runs.jsonl` with
`test-results/failures.jsonl`: FLAKY = failed and passed on the same clean commit; suspects =
failed in 2+ runs across 2+ days.
