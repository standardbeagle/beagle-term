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
   `WidgetPanel.svelte` and by `WorkOutputPanel.svelte` (for `{type: 'widget'}`
   outputs of a backgrounded command). Nothing in the frontend source currently constructs
   a `{type: 'widget'}` output, so the plain widgets below are renderable but are not
   produced by the main output path.

A kind with no loader renders as `Widget: <kind>` followed by the raw JSON. The TypeScript
`WidgetKind` union in `types/terminal.ts` also lists `sqlResult`, `noSqlResult`,
`graphqlResult`, `apiEndpoint`, `dockerContainer`, `logStream`, `markdown` and `metrics`. These have no loader and are not shipped widgets.

## Plain widgets

A plain widget receives only `data` and cannot acquire a repository binding. Loaders are in
`plainWidgetLoaders` in `WidgetRenderer.svelte`.

| Kind | Component | What it shows |
|------|-----------|---------------|
| `serverReady` | `ServerReadyWidget` | "Server Ready", the URL as a button that opens it in a browser or browser panel per setting (with the host's port forwarded), the port, and an optional framework badge |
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
shows "`<kind>` needs a repository or project -- open it as a panel."

| Kind | Component |
|------|-----------|
| `gitStatus` | `GitStatusWidget` |
| `gitDag` | `GitDagWidget` |
| `gitBlame` | `GitBlameWidget` |
| `gitBisect` | `GitBisectWidget` |
| `gitConflict` | `GitConflictWidget` |
| `gitHistory` | `GitHistoryWidget` |

Their behaviour is described in [Git Integration](/features/git-integration).

A panel is identified by (session manager id, repository path, kind). Both come from the
object that spawned it, so `git status`, `cd ../web`, `git status` produces two panels.
Running the command again in the same working tree refreshes the existing panel.

- **Disconnect** freezes a panel: it stops querying, keeps its last data on screen marked
  stale, and **Reconnect** resumes against the same binding. **Close** removes it.
- **Persistence.** A panel's binding is saved with the desktop layout, with the few arguments
  its contents were made from (a graph's count, a blame's file, a preview's base). A restored
  panel starts empty and fetches its contents again. A blame that names no file is not saved.
  [Git Integration](/features/git-integration) lists the request each panel uses.

Source: `src/BeagleTerm.Frontend/src/lib/stores/widget-panels.svelte.ts`.

## HTTP client (`httpRequest`)

An editable request beside its last response, as a widget panel bound to a session and sent from
that session's host. It is opened on purpose with `bctl http` (or the MCP `http_request`
tool); a `curl` or `wget` you type always runs the real program. Typed credentials are blanked when
the panel or a collection is saved. See [http-client.md](http-client.md).

## Plugin widgets

A kind that is not built in is looked up in the plugin registry
(`pluginRegistry.getWidget(kind)`) and rendered through `PluginWidgetWrapper`. See the
[Plugin Development](/plugins/manifest) guide.

## Troubleshooting

- If a widget shows `Widget: <kind>` with JSON, no loader or plugin is registered for that
  kind.
- If a panel shows stale data, it is disconnected; use Reconnect.
- A render failure shows "Widget render error (`<kind>`)" with a Retry button.
