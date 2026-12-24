---
paths:
  - "tests/BeagleTerm.Tests/**/*.cs"
  - "tools/lint/test-hygiene-allowlist.txt"
---

# Test hygiene — structural guard against flakes

Enforced by `tests/BeagleTerm.Tests/Hygiene/TestHygieneInvariantTests.cs` (fast gate), one `[Fact]`
per rule. It scans `tests/BeagleTerm.Tests/**/*.cs` with comments and string literals stripped
(R9 keeps the literals, and also scans the vitest, Playwright and Go test trees).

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

- **R9** A test never computes a path into the shared temp directory: no `Path.GetTempPath` (called or
  as a method group), `GetTempFileName`, `Directory.CreateTempSubdirectory`, `GetEnvironmentVariable("TMPDIR")`
  (or `TEMP`/`TMP`) or `"/tmp…"` literal (C#); no `tmpdir()`, `process.env.TMPDIR` or `'/tmp…'` (vitest
  under `src/BeagleTerm.Frontend/src`, the Playwright tree); no `os.TempDir()`, `os.MkdirTemp("", …)`,
  `os.CreateTemp("", …)`, `os.Getenv("TMPDIR")` or `"/tmp…"` (Go `*_test.go` under `tools/`). A temp
  directory made INSIDE one the test owns (`os.MkdirTemp(t.TempDir(), …)`, `mkdtempSync(join(dir.path, …))`)
  is fine. So
  no fixed name there, and no listing, glob or socket there. A test that needs disk takes its OWN
  directory — a random name, mode 0700, removed when the test ends, passed or failed — from the one
  helper per language, which is the only file allowed to touch the shared directory:
  `TestTempDir.Create("x")` (C#, `Helpers/TestTemp.cs`; `using`, or a field disposed in `Dispose`),
  `useTestTempDir()` (vitest, `src/test-setup/temp-dir.ts`), the `tempDir` fixture or `testTempDir()`
  (Playwright, `fixtures/temp.ts`), `t.TempDir()` (Go; `shortTempDir(t)` in `tools/bctl` for a socket). Everything goes inside it, Unix sockets
  included (`sun_path` is 108 bytes; product sockets go through `SocketPathBuilder`, whose fallbacks
  shorten what does not fit). A product location is reached the way the product reaches it, through
  `BeagleTermPaths`: the test host points every `BEAGLE_*_DIR` (runtime excepted) and
  `BEAGLE_PATHS_FILE` at its private root (`TestPathSettingsIsolation`). A file or git capability is
  reached through the capability, whose containment (`ResolveContainedChild`) is then under test too.
  A path that is only a string and is never opened is a neutral one (`/work/x`), not `/tmp`. A path on
  a REMOTE host (a WSL distro, an SSH container) is made there with `mktemp -d` and removed. The keys
  are per class (C#, `class <Name>`) and per file (others, `file`), under rules `R9`, `R9-vitest`,
  `R9-playwright` and `R9-go` — so an allowlisted class or file can gain a second use unseen: the entries
  are migration debt to be removed, not a place to add to. **R9-fixed**: no fixed
  name either, under the run root or under the shared directory in a class still allowlisted for R9 —
  `Path.Combine(TestTemp.Root, "literal", …)` is one path for every test host of the run and every parallel
  class; `Path.Combine(Path.GetTempPath(), "literal"…)`, or a `"/tmp/name"` the test writes, is one path for
  every run on the machine (statement keys). Test daemons' state roots follow `TestTemp.Root` too
  (`SessionServer.TestStateRootParent`). A log a failure needs goes under `test-results/` (kept),
  not the run root (removed when the run ends, pass or fail). Helpers that place a test's directory:
  `TestTemp.cs` (the run root: `beagle-run-th-<random>`, exclusive create, `owner.json`,
  failing loudly rather than falling back to the bare temp directory) and `ShortSocketDir` (socket tests:
  `$XDG_RUNTIME_DIR/btt-*`, else `<temp>/btt-*`, else — on Unix, when that temp directory is too long for a
  runtime endpoint, as a CI runner's is — `/tmp/btt-*`; never under the deep run root); both sweep their
  leftovers by the owner rule (pid + start time) at start. A machine's temp path is part of every socket path:
  `LongTempRootTests` runs the helpers under one as long as the runners'.
  Why: the self-hosted Linux runners' shared `/tmp` held ~4,500 test leftovers (test-host roots, a
  history file per host, sockets of killed host processes, dotnet's own diagnostics files), and a test
  that listed the temp directory failed on them five runs in a row. CI test jobs also run with
  `TMPDIR` at the job's `RUNNER_TEMP` (`.github/actions/private-temp`), which the runner empties.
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
`<text>` is `class <Name>` for R1/R2/R5/R6/R9, `file` for R9-vitest/R9-playwright/R9-go, and the
normalized offending statement for R3/R4 — never a line number. A failing rule prints the exact keys to paste. Entries are debt: the rationale says
why it is safe *today* (`debt: ...`). An entry that no longer matches fails its rule — delete it
when you fix the code, so the list only shrinks. Fix R1/R2 for real; do not allowlist them.

## Finding flakes

`tman flakes` (`scripts/flake-report.ps1`) joins `test-results/runs.jsonl` with
`test-results/failures.jsonl`: FLAKY = failed and passed on the same clean commit; suspects =
failed in 2+ runs across 2+ days.
