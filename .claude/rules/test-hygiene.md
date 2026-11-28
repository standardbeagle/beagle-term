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
  `SessionServer.CreateIsolatedForTests()`. Do not allowlist it.

xUnit allows one `[Collection]` per class; any serial collection satisfies R1/R3/R5/R6.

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
