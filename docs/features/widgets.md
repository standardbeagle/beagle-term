---
id: widgets
title: Widget System
sidebar_label: Widget System
sidebar_position: 4
---

# Widget System

BeagleTerm renders structured PowerShell output as tables, and renders a smaller set of
payloads as widgets. This page lists the widgets that have a renderer today and how each
one is reached.

## How output becomes a widget

1. A PowerShell object reaches the backend. A converter in
   `src/BeagleTerm.Services/Converters/` (`GitObjectConverter`, `FileSystemObjectConverter`,
   `ProcessObjectConverter`, ...) assigns it an `ObjectKind` and a widget kind string, which
   the frontend receives as `ObjectData.widget`.
2. An object that carries a `__BeagleWidget` property (the bundled PowerShell scripts under
   `src/BeagleTerm.Core/PowerShell/Scripts/` set it) is tagged with that kind by
   `PluginWidgetConverter`.
3. In the main output stream an object is shown by `ObjectTable.svelte`. Git objects also
   spawn a **widget panel** (see below).
4. `WidgetRenderer.svelte` maps a widget kind to a component. It is mounted by
   `WidgetPanel.svelte` and by `BackgroundProcessList.svelte` (for `{type: 'widget'}`
   outputs of a backgrounded command). Nothing in the frontend source currently constructs
   a `{type: 'widget'}` output, so the plain widgets below are renderable but are not
   produced by the main output path.

A kind with no loader renders as `Widget: <kind>` followed by the raw JSON. The TypeScript
`WidgetKind` union in `types/terminal.ts` also lists `httpRequest`, `sqlResult`,
`noSqlResult`, `graphqlResult`, `apiEndpoint`, `dockerContainer`, `logStream`, `markdown`
and `metrics`. These have no loader and are not shipped widgets.

## Plain widgets

A plain widget receives only `data` and cannot acquire a repository binding. Loaders are in
`plainWidgetLoaders` in `WidgetRenderer.svelte`.

| Kind | Component | What it shows |
|------|-----------|---------------|
| `serverReady` | `ServerReadyWidget` | "Server Ready", the URL as a button that opens it in a new window, the port, and an optional framework badge |
| `testResult` | `TestResultWidget` | "Tests Passed" / "Tests Failed", a pass/fail/skip bar, counts, optional duration and file |
| `compilationError` | `CompilationErrorWidget` | One error: code, message, and `file:line:column` |
| `buildResult` | `BuildResultWidget` | Success or failure banner with optional tool name and duration |
| `stdinPrompt` | `StdinPromptWidget` | The prompt text, a text field and a Send button that sends `pty:input` for the process |
| `progress` | `ProgressWidget` | Label, percent, bar, optional ETA and a current/total detail line |
| `serviceStatus` | `ServiceStatusWidget` | Service name, status dot, optional port, health and uptime |
| `apiResponse` | `ApiResponseWidget` | An HTTP response with collapsible request headers, request body and response headers |
| `dbResultGrid` | `DbResultGridWidget` | A query result grid with a collapsible query |
| `fileGrid` | `FileGridWidget` | File and directory rows (listings, disk usage, file search) |
| `processGrid` | `ProcessGridWidget` | Process rows |
| `serviceGrid` | `ServiceGridWidget` | Service rows |
| `networkGrid` | `NetworkGridWidget` | Connections, listeners, interfaces, ping, trace and port-test rows |
| `codeGrid` | `CodeGridWidget` | Code symbols, functions, types, search results and complexity reports |
| `transferProgress` | `TransferProgressWidget` | A file transfer: bar, speed and ETA, a Cancel button while active and Retry after an error; reads state from the transfer store by `transferId` |

The six grid widgets (`dbResultGrid`, `fileGrid`, `processGrid`, `serviceGrid`,
`networkGrid`, `codeGrid`) sort by clicking a column header and page 50 rows at a time.
The converters assign `fileGrid`, `processGrid`, `serviceGrid`, `networkGrid`, `codeGrid`,
`dbResultGrid` and `apiResponse`; the bundled PowerShell scripts set the same names through
`__BeagleWidget`.

`serverReady`, `testResult`, `compilationError` and `buildResult` also exist as typed
notification payloads (`src/BeagleTerm/Notifications/NotificationTypes.cs`).

## Session-bound git panels

These need a repository binding and render only as a panel. Without one, `WidgetRenderer`
shows "`<kind>` needs a repository -- open it as a panel."

| Kind | Component |
|------|-----------|
| `gitStatus` | `GitStatusWidget` |
| `gitDag` | `GitDagWidget` |
| `gitBlame` | `GitBlameWidget` |
| `gitBisect` | `GitBisectWidget` |
| `gitConflict` | `GitConflictWidget` |

Their behaviour is described in [Git Integration](/features/git-integration).

A panel is identified by (session manager id, repository path, kind). Both come from the
object that spawned it, so `git status`, `cd ../web`, `git status` produces two panels.
Running the command again in the same working tree refreshes the existing panel.

- **Disconnect** freezes a panel: it stops querying, keeps its last data on screen marked
  stale, and **Reconnect** resumes against the same binding. **Close** removes it.
- **Persistence.** Only `gitStatus`, `gitBisect` and `gitConflict` are saved with the
  desktop layout and restored after a reload. A restored panel starts empty and refills
  itself (`git:statusRefresh`, `git:bisect:status`, `git:mergeState`). `gitDag` and
  `gitBlame` are not restored, because their contents come from a command with arguments
  the binding does not store.

Source: `src/BeagleTerm.Frontend/src/lib/stores/widget-panels.svelte.ts`.

## HTTP client (`httpRequest`)

Typing a standalone `curl` or `wget` in the input bar opens a Postman-style client instead of
printing curl's text. The daemon of the session's host decides whether it can take the line
(`HttpCommandLine.Decide`, `src/BeagleTerm.SessionServer/Capabilities/Http/`), sends the request
itself, and reports one `httpRequest` object. The frontend renders it and decides nothing.

**What it takes.** The URL, including `--url`. Also:

- `-X`, `-H`
- `-d`, `--data-raw`, `--data-binary`, `--data-urlencode` (repeated values are joined with `&`)
- `--json`, `-F` and `--form-string` (text fields only)
- `-u`, `--oauth2-bearer`, `-A`, `-e`, `-b` (in its `name=value` form)
- `-L`, `-k`, `-I`, `-G`, `-g`, `--compressed`, `-m`, `-f`, plus silent and verbose flags

For wget: the URL, `--method`, `--header`, `--body-data`/`--post-data`, `--user`/`--password`,
`--no-check-certificate`, `-T`, `-U`, and `-O -` (required).

**What it never takes.** Anything that changes what curl would do in a way the client cannot
reproduce runs the real program exactly as before. That includes:

- an unknown flag, or output flags (`-o`, `-w`, `-D`)
- `@file` data or headers, file form fields (`-F f=@x`)
- URL globbing, more than one URL
- shell syntax (`|`, `>`, `$VAR`, backticks, `;`)
- PowerShell mode (bash mode off)

**Escape hatch.** `command curl …` or `curl.exe …` always runs the real program.

**The panel.** The request side has:

- method and URL
- query-parameter and header tables
- a body: raw, JSON, form-urlencoded or multipart text fields
- auth: bearer, basic or API key
- options: `-k`, `-L`, `--compressed`, `-f`, timeout
- Send and Cancel

The response side shows status, time, size, headers, and the body as collapsible JSON or raw text,
with Copy body. `-k` is shown as a warning on both sides.

Copy as curl is formatted by the daemon (`CurlFormatter`) and round-trips through the parser. It
redacts `Authorization`, `Cookie` and API-key values unless *include credentials* is ticked.

"Open as panel" makes an `httpRequest` widget panel. Its binding persists the request
**definition** only. A reload restores the definition and never re-sends it: the refill is a local
`http:restore` that never reaches the wire.

**History, collections, environments.** History is the host's, in memory, with 200 entries at most.
Collections and environments are files on the session's host: `collections.json` and
`environments.json` under `<data dir>/http-client/` (`BeagleTermPaths.HttpClientDirectory`). Each
file is `{ "version": 1, "items": [...] }`.

Writes go to a temp file that is then renamed into place. The limits are:

- 4 MB per file
- 100 collections of 500 requests each
- 50 environments of 500 variables each

A file that cannot be read is reported. The next save moves it aside as `<name>.bad-<stamp>`.

Environments substitute `{{var}}`. `{{secret:NAME}}` names a BeagleTerm secret. The host resolves
it at send time, and its value is never written to a file, sent to the frontend or logged. A save
that contains a held secret's value is refused.

The RPCs are `http.send`, `http.history`, `http.parse`, `http.format`, and
`http.collections.*` / `http.environments.*`. Cancel aborts `http.send` through `$/cancelRequest`.

## Plugin widgets

A kind that is not built in is looked up in the plugin registry
(`pluginRegistry.getWidget(kind)`) and rendered through `PluginWidgetWrapper`. See the
[Plugin Development](/plugins/manifest) guide.

## Troubleshooting

- If a widget shows `Widget: <kind>` with JSON, no loader or plugin is registered for that
  kind.
- If a panel shows stale data, it is disconnected; use Reconnect.
- A render failure shows "Widget render error (`<kind>`)" with a Retry button.
