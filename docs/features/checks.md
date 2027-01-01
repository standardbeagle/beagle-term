# Checks: build, test and lint status

BeagleTerm notices when a terminal runs a build, a test run or a lint. It keeps what each one found and
shows it beside the terminals.

- A **Checks** chip on the terminal block.
- A **Checks panel**: one row per tool, each diagnostic as `file:line` that opens the editor, failed tests
  by name, and **Rerun**.
- A one-line summary on the dock card, for example `build ✓ · test 2 failed · lint 3⚠`.
- Failing tests and lint errors are **findings**: the run did its job and delivered a verdict, so they are
  shown, never as a failure of the terminal. Only a run the machinery failed (a missing tool, a kill, a
  harness that could not read its results) is red and asks for attention. See *The outcome* below.
- For agents: `bctl check` and the `checks_get` / `check_report` MCP tools.

## Who decides: the daemon

Everything is decided by the session daemon of the host the command ran on (`SessionServer/Checks/`).
The GUI, the page and `bctl` only pass facts and render. The daemon sees every byte a terminal
writes, whether or not a window is attached. The GUI's old watch rules saw only what reached that one
window, and matched any line that contained "error". They are gone.

| Piece | File |
| --- | --- |
| Which commands are checks | `CheckRecognizer` |
| Bytes to lines (ANSI stripped, `\r` redraws, bounded) | `CheckLineAssembler` |
| Incremental output parsers | `CheckOutputParser` |
| Structured reports | `CheckReportParser`, `CheckReportLocator` |
| Run lifecycle, latest per tool, bounded history | `CheckStore` |
| Persisted record | `CheckRecordFile` |
| Following a process's output and exit | `CheckTracker` (hooked in `ProcessRpcHandler`) |
| RPCs and broadcast | `CheckRpcHandler` |

### What is recognised

A command is recognised when it reaches the daemon's spawn path. That covers:

- a native command typed in a PowerShell tab, which runs in an inline terminal;
- a desktop terminal tile;
- `bctl op start`;
- an adopted command terminal.

The program is matched by its bare name. A path and `.exe` / `.cmd` are stripped, and leading
`VAR=value`, `env`, `time`, `nice` and `sudo` are skipped.

| Tools | Kind |
| --- | --- |
| `dotnet build/publish/pack`, `msbuild`, `tman build` | build |
| `dotnet test`, `tman gate/test/testf/affected/security` | test |
| `dotnet format` | lint |
| `cargo build/check` / `test` / `clippy` | build / test / lint |
| `go build/install` / `test` / `vet`, `golangci-lint`, `staticcheck` | build / test / lint |
| `npm`/`pnpm`/`yarn`/`bun` scripts named `test*`, `lint*`, `check*`, `typecheck`, `build*`, plus `exec`/`dlx`, `npx` | by script name |
| `vitest`, `jest`, `mocha`, `playwright test`, `tman vitest` | test |
| `eslint`, `svelte-check`, `tman check` | lint |
| `tsc`, `vue-tsc` | build |
| `pytest` | test |
| `python -m X`, `uv`/`poetry`/`pipenv run X` | same kind as `X` (not a check if `X` is unknown) |
| `ruff`, `mypy`, `pyright`, `flake8`, `pylint` | lint |
| `make`, `ninja`, `cmake --build`, `ctest`, `gradle`, `mvn` | build / test |

Output parsers exist for:

- MSBuild and the .NET terminal logger;
- VSTest and Microsoft Testing Platform summaries and failed tests;
- tsc, in both the paren style and the `--pretty` style;
- vitest and jest;
- eslint stylish output;
- svelte-check, both human and machine output;
- cargo, clippy and `cargo test`;
- `go build`, `go vet` and `go test`;
- pytest, ruff and mypy;
- gcc and clang.

When a summary line is printed, the counts come from it. Otherwise they come from what was seen line by
line.

### Recognizers from config

A tool the table does not know can be taught without changing the daemon. A `recognizer` entry in a
KDL config maps an argv pattern to `{kind, tool, parser}`:

```kdl
recognizer "kw" {
    match "kw" "build"      kind="build"
    match "kw" "verify"     kind="test"
    match "kw" "check|diff" kind="lint"
    parser "exec" "kw" "beagle-check"
}
```

With that entry, typing plain `kw check` lights up the Checks chip as a lint, and `kw build` as a build:
a run takes the kind of the `match` line it fits (a line without `kind=` takes the recognizer's `kind`). The entry can live in two places:

- **A repository's config**: `<repo>/.beagleterm/*.kdl`. It applies only after the user trusts it
  (see [project-config.md](project-config.md)).
- **The user's config**: `~/.beagleterm/config/*.kdl` on the host the terminal runs on, beside
  `~/.beagleterm/plugins`. It is the user's own, so it applies without a question. Run
  `BeagleTerm.SessionServer --paths` to see the directory (`tool config`).

**Precedence is fixed:**

1. a trusted project config;
2. then the user's config;
3. then the built-in table above.

Within one config, files apply in name order and entries in file order. The first pattern that matches
wins. A project can therefore change how `go test` is read in that repository, and the user's config can
add a tool everywhere. Neither can be reached by an untrusted repository. `bctl project config`
lists the recognizers in effect in this order.

A recognizer names one of three parsers:

- **A built-in family**, such as `"go"` or `"generic"`. These are the output parsers listed above.
- **`json-lines`**: each output line that is a JSON object is read through a field map. A line with the
  `test` field is a test outcome, and a line with `message` is a diagnostic.
- **`exec <adapter>`**: the adapter reads the captured output and writes one check record. See the
  next section.

#### The exec adapter

While the command runs, the chip shows what the generic `file:line` parser finds. When the command
ends, the daemon runs the adapter and the adapter's record replaces those findings. The run's
`source` is then `adapter`.

| | |
| --- | --- |
| How it runs | As the daemon's user, on the terminal's host, from the configured argv array. **Never through a shell.** A program path with a separator (`./tools/kw-check`) is taken against the repository root, or the user's config directory for user config. A bare name is looked up on `PATH`. |
| Working directory | The run's cwd. |
| stdin | The command's output after secret redaction: the bytes the terminal's ring holds. Only the last 4 MB is passed. If nothing streamed, the end of the screen is passed. |
| Environment | `BEAGLE_CHECK_EXIT_CODE`, `BEAGLE_CHECK_KIND` (the kind of the `match` line the run fit), `BEAGLE_CHECK_TOOL`, `BEAGLE_CHECK_ARGV` (a JSON array), `BEAGLE_CHECK_CWD`. |
| stdout | One check record: exactly the `check.report` params, the same document `bctl check report --format beagle-json` reads. It is validated by the same function (`CheckRpcHandler.ValidateReport`) and read by the same reader (`ReadFindings`). |
| Bounds | 30 s, after which the process tree is killed. At most 1 MB on stdout, after which it is killed. stderr is cut off at 16 KB. |
| State | The record's `passed` or `failed` wins over the exit code. A cancelled run stays cancelled, and its adapter is not run. |

If the adapter fails, the run keeps what its output said. That happens when it cannot start, exits
non-zero, times out, writes too much, writes no JSON, or writes a record the validation refuses. The
run's `adapterError` says why, for example `exited with code 3: no kw project here` or `wrote a record
that was refused: diagnostics must be an array`. The daemon log names the recognizer.

**An adapter runs only from trusted config.** An untrusted or declined project config contributes no
recognizer at all, so its patterns do not match and its adapter never runs.

### Structured reports

When the run ends, the daemon reads a report the run wrote, if it can find one, and merges it over what
the output said. It finds a report in two ways:

- **Named in the arguments.** It reads `--junitxml`, `--outputFile` / `--output-file`, `-o` with a JSON
  format, and `--logger trx;LogFileName=…` (with `--results-directory`).
- **Written by tman.** It takes the newest `*.trx` or `*.vitest.json` in `<repo>/test-results/runs`.

It reads four formats: **TRX**, **JUnit XML**, **vitest/jest JSON** and **eslint JSON**. Limits:

- A report is at most 16 MB.
- XML is parsed with DTDs prohibited and no resolver.
- JSON depth is at most 64.
- At most 8 candidate files are read.
- A report older than the run is ignored.
- A malformed file is ignored.

### Bounds

- Each run keeps at most 200 diagnostics and 100 failed tests. The counts still include everything; a run
  that hit a cap says `truncated`.
- Messages are at most 500 characters, and are cut to one line.
- A line is at most 4096 characters. After 64 MB of output, parsing falls back to the screen's tail.
- At most 64 runs can be in flight. When a new one starts past that, the oldest is ended as cancelled.
- History is 100 finished runs. The latest run of each (repo, kind, tool) is evicted last.

### Persistence

Finished runs are mirrored to `checks.json` in the daemon's data directory (`BeagleTermPaths.ChecksPath`,
one per instance and host). The file is written to a temp file, flushed to disk and then renamed over the
old one. It is written only when there is free space, and is at most 1 MB; the oldest runs and their
lists are shrunk to fit.

On restart the runs are read back marked `recovered`. A run that was still going is not kept, and
nothing is ever re-run on restore.

### Paths are not trusted

A diagnostic's path is whatever the tool printed. The panel turns a relative path into an absolute one by
joining it to the run's cwd. It opens the file through the editor overlay's own file capability, with
that capability's rules.

A report path given to `check.report` must be absolute. The daemon parses it with the caps above.

The command line kept for Rerun goes through `SecretText.Redact`. Events never carry the command line,
the arguments or any output: only the id, kind, tool, state, repository and counts.

## Wire

### Daemon RPCs

| Method | Parameters | Answer |
| --- | --- | --- |
| `check.list` | `repoRoot?` or `cwd?`, `history?`, `subscribe?` | `{runs, daemonInstanceId}` |
| `check.get` | `id` | `{run}`, or `not-found` |
| `check.report` | see below | `{run}` |

`check.report` takes:

- `kind` and `tool`, which are required to start a run;
- `state`;
- counts;
- `file`;
- `diagnostics[]` and `failedTests[]`;
- `cwd`, `repoRoot`, `command` and `exitCode`;
- `id`, to finish or update a run reported as `running`.

A run has these fields:

| Field | What it holds |
| --- | --- |
| `id`, `kind`, `tool` | Identity and what kind of check it is. |
| `command`, `argv`, `cwd`, `repoRoot` | What ran and where. |
| `processId`, `sessionManagerId` | The process it ran in. |
| `startedAt`, `endedAt`, `durationMs` | Timing. |
| `state` | `running`, `passed`, `failed` or `cancelled`. |
| `exitCode` | The process's exit code. |
| `outcome` | `{outcome, cause, cancelledBy, alerts}` once it ended; null while running. See below. |
| `counts` | `errors`, `warnings`, `passed`, `failed`, `skipped`. |
| `diagnostics` | Each has `file`, `line`, `col`, `severity`, `code`, `message`. |
| `failedTests` | Each has `name`, `message`, `file`, `line`. |
| `source` | `output`, `report`, `reported` or `adapter`. |
| `adapterError` | Why a config recognizer's exec adapter gave no record, or null. |
| `truncated`, `recovered` | The flags described above. |

The state is decided this way:

- A stop requested by `process.kill` or an operation cancel, or exit code 130, 137 or 143 (or Ctrl+C on
  Windows), means **cancelled**.
- Otherwise, exit code 0 means **passed**.
- Otherwise the run **failed**.

### The outcome

`state` says what the run found; `outcome` says whether the run itself worked, in the vocabulary every
finished command, terminal, operation and fleet run shares (`RunOutcome` in `BeagleTerm.Core`, the same exit
table tman and fleet-run use): `passed`, `failed-verdict`, `infra-failed`, `cancelled` or `unknown`
(`CheckOutcomes.For`):

- A `failed` run with failing tests or errors, or one that exited 1..127, is `failed-verdict`: a finding.
- A program that crashed (a crash signal, or a crash status on Windows) is `failed-verdict` with the cause `crashed`.
- No exit code alone is `infra-failed`, also not 75, 124, 126 or 127: the program, or a script around it, can return each.
  Only a `testwalk` run says by its exit that the harness or the host failed: 2, 3, 5, 6 and 7; 1 and 4 are verdicts.
- Exit 137 that nobody asked for is `unknown`: something killed it, and nothing says what.
- A failed run of a test tool whose output is read for tests (dotnet, tman, vitest, jest, cargo, go, pytest), in which no test and no
  error was seen, is `unknown`, with the cause `no-test-seen`: its tool may have broken before the first test. What a report file, an
  adapter or a client says is believed.
- A command that runs under tman and leaves with 75, 124, 125, 126 or 127 is `unknown`: tman leaves with them itself, and so can the
  program.
- `alerts` is true for `infra-failed` and for a cancel by the system. It is the only thing that turns a run
  red (the needs-attention ring); the window renders it and never re-decides from `state` or `exitCode`.
  Desktop attention (`kind: 'finished'`) is raised separately for any run that changes to `failed` (not
  recovered), including `failed-verdict` runs where `alerts` is false.

### Events

- **Event bus:** `check.started`, `check.updated` and `check.finished` (`tests/fixtures/event-schema.v1.json`).
  `check.updated` is throttled to one every 750 ms.
- **Window broadcast:** subscribers get `check.changed {phase, run}`.

### GUI and page

- `CheckMessageHandler` relays `check:list`, which subscribes the window, and `check:get`.
- `SmHandler` routes `check.changed` as `check:changed` (host-wide).
- The page's `checksStore` (`lib/stores/checks.svelte.ts`) mirrors what the daemon sent. It never decides
  anything itself.

## The window

- **Chip.** A terminal block whose process is a recognised run shows **Checks · 1 error**. The chip has a
  colored dot for running, findings, passed, or (red) a run the machinery failed. Clicking it opens the panel. Nothing opens a panel on its
  own.
- **Panel** (widget panel kind `checks`).
  - It is bound to (host, repository) and owned by the terminal's tab, the same identity and restore
    rules as a git panel. On restore its contents are fetched again with `check:list`; they are never
    kept.
  - It has one row per (kind, tool), with a state ring: running is *working*, a run whose outcome
    alerts is *needs attention*, anything else that ended is *ready* — failing tests included. Each row shows counts, duration and "2m ago".
  - It groups diagnostics by file. Clicking `file:line` opens the editor at that line. Failed tests are
    listed by name.
  - **Rerun** runs the recorded command line, argv and cwd as a new block in the terminal it ran in,
    through the same spawn path a restart uses. It does not ask for confirmation.
- **Command palette.** "Checks" in the go-to overlay opens the panel for the current project.
- **Dock card.** A docked tab shows its runs in one line (`build ✓ · test 2 failed · lint 3⚠`).
- **Attention.** A run that ends failed calls `attentionStore.request(…, {durable: false, kind:
  'finished'})`. The attention store already refuses to light a desktop you are looking at. The drawer
  keeps what you missed.

## Agents

```
bctl check list [--repo <dir>] [--history] [--json]
bctl check get <id> [--json]
bctl check report --kind test --tool pytest --state failed --file report.xml
mytool check --json | bctl check report --format beagle-json --file -
```

`--format beagle-json` reads one check record, exactly the `check.report` params, from stdin (`--file -`)
or a file, and prints the daemon's reply as JSON with the run's `id`. A record without `cwd` reports from
the current directory. The daemon validates the record and names the field it refuses. It refuses a
negative or non-integer count, a severity other than error, warning or info (or a known spelling such as
`warn`), a diagnostic without a message, more than 5,000 diagnostics or failed tests, and params over
1 MB. It keeps the first 200 diagnostics and 100 failed tests, marks the run truncated, and the counts
include the rest.

The MCP tools are `checks_get` (with `id`, or with `repo` and `history`) and `check_report`.

### Tools that report themselves

[testwalk](https://github.com/standardbeagle/testwalk) (0.2.7 and later) reports its own runs this way, so there is no
recognizer for it: one would list each run twice, and would miss a run that no terminal shows.

- Each tier is a check (`testwalk <tier>`), begun as `running` and finished by its `id` with the counts, the failed tests
  and `file:line`. The builds are one more (`testwalk build`).
- It works wherever `bctl` reaches a daemon: a terminal, `bctl op start`, an agent's turn, or a service's child process
  with no terminal. A check with no terminal has no `processId`; it is in the panel, but on no terminal block's chip.
- The run is kept by the daemon of the host it ran on, under the checkout it ran in. A window shows it when it is
  connected to that host.

## Not covered

- Commands run inside PowerShell's own pipeline, such as `& dotnet build | Out-String`, produce console
  output, not a terminal. The daemon does not see them as checks.
- There is no OSC form for a program to report its own checks; `bctl check report` covers that.
- The left rail's desktop rows do not show the summary yet. Only the dock card does.
