# Checks: build, test and lint status

BeagleTerm notices when a terminal runs a build, a test run or a lint. It keeps what each one found and
shows it beside the terminals.

- A **Checks** chip on the terminal block.
- A **Checks panel**: one row per tool, each diagnostic as `file:line` that opens the editor, failed tests
  by name, and **Rerun**.
- A one-line summary on the dock card, for example `build ✓ · test 2✗ · lint 3⚠`.
- Attention on the desktop when a run fails while you are not looking at it.
- For agents: `beaglectl check` and the `checks_get` / `check_report` MCP tools.

## Who decides: the daemon

Everything is decided by the session daemon of the host the command ran on (`SessionServer/Checks/`).
The GUI, the page and `beaglectl` only pass facts and render. The daemon sees every byte a terminal
writes, whether or not a window is attached. The GUI's old watch rules saw only what reached that one
window, and matched any line that contained "error". The build, test, compile-error and cargo rules have
been removed from `BuiltInWatchRules`. The dev-server and Vite HMR rules stay, because they are not checks.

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
- `beaglectl op start`;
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
| `pytest`, `python -m …`, `uv`/`poetry`/`pipenv run …` | test |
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
| `counts` | `errors`, `warnings`, `passed`, `failed`, `skipped`. |
| `diagnostics` | Each has `file`, `line`, `col`, `severity`, `code`, `message`. |
| `failedTests` | Each has `name`, `message`, `file`, `line`. |
| `source` | `output`, `report` or `reported`. |
| `truncated`, `recovered` | The flags described above. |

The state is decided this way:

- A stop requested by `process.kill` or an operation cancel, or exit code 130, 137 or 143 (or Ctrl+C on
  Windows), means **cancelled**.
- Otherwise, exit code 0 means **passed**.
- Otherwise the run **failed**.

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
  colored dot for running, failed or passed. Clicking it opens the panel. Nothing opens a panel on its
  own.
- **Panel** (widget panel kind `checks`).
  - It is bound to (host, repository) and owned by the terminal's tab, the same identity and restore
    rules as a git panel. On restore its contents are fetched again with `check:list`; they are never
    kept.
  - It has one row per (kind, tool), with a state ring: running is *working*, failed is *needs
    attention*, passed is *ready*. Each row shows counts, duration and "2m ago".
  - It groups diagnostics by file. Clicking `file:line` opens the editor at that line. Failed tests are
    listed by name.
  - **Rerun** runs the recorded command line, argv and cwd as a new block in the terminal it ran in,
    through the same spawn path a restart uses. It does not ask for confirmation.
- **Command palette.** "Checks" in the go-to overlay opens the panel for the current project.
- **Dock card.** A docked tab shows its runs in one line (`build ✓ · test 2✗ · lint 3⚠`).
- **Attention.** A run that ends failed calls `attentionStore.request(…, {durable: false, kind:
  'finished'})`. The attention store already refuses to light a desktop you are looking at. The drawer
  keeps what you missed.

## Agents

```
beaglectl check list [--repo <dir>] [--history] [--json]
beaglectl check get <id> [--json]
beaglectl check report --kind test --tool pytest --state failed --file report.xml
mytool check --json | beaglectl check report --format beagle-json --file -
```

`--format beagle-json` reads one check record, exactly the `check.report` params, from stdin (`--file -`)
or a file, and prints the daemon's reply as JSON with the run's `id`. A record without `cwd` reports from
the current directory. The daemon validates the record and names the field it refuses. It refuses a
negative or non-integer count, a severity other than error, warning or info (or a known spelling such as
`warn`), a diagnostic without a message, more than 5,000 diagnostics or failed tests, and params over
1 MB. It keeps the first 200 diagnostics and 100 failed tests, marks the run truncated, and the counts
include the rest.

The MCP tools are `checks_get` (with `id`, or with `repo` and `history`) and `check_report`.

## Not covered

- Commands run inside PowerShell's own pipeline, such as `& dotnet build | Out-String`, produce console
  output, not a terminal. The daemon does not see them as checks.
- There is no OSC form for a program to report its own checks; `beaglectl check report` covers that.
- The left rail's desktop rows do not show the summary yet. Only the dock card does.
