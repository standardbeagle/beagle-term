---
paths:
  - "tests/BeagleTerm.Tests/**/*.cs"
  - "tools/lint/test-hygiene-allowlist.txt"
---

# Test hygiene — structural guard against flakes

Enforced by `tests/BeagleTerm.Tests/Hygiene/TestHygieneInvariantTests.cs` (fast gate), one `[Fact]`
per rule. It scans `tests/BeagleTerm.Tests/**/*.cs` with comments and string literals stripped
(R9 and R12 keep the literals; R9 also scans the vitest, Playwright and Go test trees).

## Why

xUnit runs test collections in parallel (`xunit.runner.json`). A class with no `[Collection]` is
its own collection; a `[Collection("X")]` with no `[CollectionDefinition("X")]` is an *implicit*
collection — serial with itself, parallel with everything else. Only a collection defined with
`DisableParallelization = true` runs alone (xUnit runs those after every parallel collection, one
at a time). Under full-suite load the thread pool stalls 8-20s.

Every rule is a flake this suite has had. A failing rule prints why it exists and the fix.

## Rules

- **R1** A class that calls `Environment.SetEnvironmentVariable`, itself or through a helper, is in a
  `DisableParallelization` collection (`ProcessEnvironment`). Exempt: a `[ModuleInitializer]`.
- **R2** Every `[Collection("X")]` has a `[CollectionDefinition("X", ...)]`.
- **R3** No upper bound on elapsed time in an assertion: use `PerfBudget` (below). A serial collection
  passes too, but the whole suite waits for it.
- **R4** An awaited `ReadLineAsync()`, a `WaitForExit()` or a bare `await x.Task;` carries a bound on the
  same statement.
- **R5** `WorkspaceConnectionManager.Default` / `WslConnectionManager.Default` only in a serial
  collection (`ConnectionManagerSingleton`). Better: a private manager.
- **R6** `SqliteConnection.ClearAllPools()` only in a serial collection. Better: `Pooling=False`.
- **R7** Never `SessionStore()`, `SessionRegistry()` or `SessionServer()` without arguments: they open and
  migrate the developer's real files. Use `TempStore.Create()`, a path overload or
  `SessionServer.CreateIsolatedForTests()`. A control socket takes `paths:` (`Helpers/PrivatePaths`), or
  the container says `controlSocket: false`. Do not allowlist it.
- **R8** No short literal limit in a wait or an assertion. Exempt: a short wait that proves something did
  NOT happen, and a best-effort cleanup wait in `try { … } catch { }`.
- **R9** A test never uses the shared temp directory, in any language, not even as a string. It takes its
  own, removes it, and keeps everything inside: `using var dir = TestTempDir.Create("x")` (C#; for a
  socket `ShortSocketDir`, because a socket path is 108 bytes at most), `useTestTempDir()` (vitest), the
  `tempDir` fixture or `testTempDir()` (Playwright), `t.TempDir()` (Go; `shortTempDir(t)` in `tools/bctl`
  for a socket). Product locations go through `BeagleTermPaths`. File and git capabilities are tested
  through the capability, so its containment is tested too. On a remote host: `mktemp -d`, then remove
  it. A path that is never opened is `/work/x`. **R9-fixed**: no path made only of literals under
  `TestTemp.Root` either. A log a failure needs goes under `test-results/`.
- **R10** Every in-process daemon a test makes is disposed in that file, or handed to what owns it.
- **R11** Never find a source file through `[CallerFilePath]`: use `Helpers/SourceTree.Root`.
- **R12** Never send a real process a signal that dumps core (SEGV, ABRT, QUIT, ...): use `kill -KILL $$`, or `exit 139`.

xUnit allows one `[Collection]` per class; any serial collection satisfies R1/R3/R5/R6.

## Time limits

A test fails because the mechanism is wrong, never because the machine was slow. Three tools:

- **Waiting for an outcome** — `TestTimeouts.Hang` (2 minutes; `TestTimeouts.HangToken()` for token
  APIs). Never a tight per-test number.
- **A duration worth watching** — `PerfBudget.Check(name, elapsed, budget)` (vitest: `perfBudget(...)`).
  It reports and never fails. `tman budgets` ranks the overruns, `tman budget-check` reruns the unsettled ones alone.
  How an overrun is judged slow code or busy machine: the head of `scripts/perf-budgets.ps1`.
- **A test about time** — drive the clock: `FakeTimeProvider`, `Helpers/CompressedTimeProvider`, or
  the production code's test override (`BackoffTime`, `OverrideBusyTimeoutForTests`, …). A production
  deadline the test can only reach on the real clock gets an internal, test-settable `TimeProvider`.

## Allowlist

`tools/lint/test-hygiene-allowlist.txt` is debt. A failing rule prints the exact key to paste; the
rationale says why it is safe *today* (`debt: ...`). An entry that no longer matches fails its rule:
delete it when you fix the code. Fix R1/R2 for real; do not allowlist them.

## Finding flakes

`tman flakes` joins `runs.jsonl` and `failures.jsonl`: FLAKY = failed and passed on the same clean
commit; suspects = failed in 2+ runs across 2+ days.
