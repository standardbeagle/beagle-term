# Status-bar items

The status bar can carry your own items beside the built-in ones. They come from two places:

- **Pushed from a terminal.** Any program in a BeagleTerm terminal, on any host (this computer, WSL, SSH), puts a
  short line there with `bctl status set` and updates it as often as it likes.
- **Configured in Settings.** Settings › Add-ons lists commands that a host runs for you, on a timer or when you
  click the item. The item shows the last line the command printed.

```sh
# A watch loop: one item, replaced in place every ten seconds.
while :; do bctl status set usage "$(ai-usage --short)" --title "$(ai-usage)"; sleep 10; done
```

## Pushed items: `bctl status`

```
bctl status set <key> <text> [--title <tooltip>] [--tone ok|warn|bad|info] [--click <command>]
bctl status clear <key>
bctl status list [--json]
```

| Part | Rule |
|---|---|
| `<key>` | 1-64 letters, digits or `. _ : -`, starting with a letter or digit. One item per key per terminal. |
| `<text>` | One short line. Escape sequences and control characters are removed, only the first non-empty line is kept, and it is cut at 80 characters with an ellipsis. `set` tells you on stderr when it shortened the text (`--json` shows `truncated`). Unquoted words are joined with spaces. |
| `--title` | The tooltip, up to 500 characters. It may have several lines. |
| `--tone` | `ok`, `warn`, `bad` or `info`: the item's colour. With no tone it uses the bar's normal colour. |
| `--click` | A command line. Clicking the item opens it in a new terminal on the item's host, on the desktop you are looking at. Without `--click`, clicking brings forward the terminal that set the item. |

An item belongs to the terminal process that set it. The session server knows that process from the terminal's
`BEAGLE_PROCESS_TOKEN`, sent as `callerToken` (AGENTS.md security item 6). Outside a BeagleTerm terminal, `set` and
`clear` are refused with `no-identity`. A terminal can replace or clear only its own items. The item goes away when
its terminal ends or when the terminal runs `clear`.

Setting the same key again replaces the item in place. Setting the same text again changes nothing, so the windows
are not told and nothing flickers. A terminal can hold 8 items and a host 64. Past either limit, `set` is refused
with `too-many`.

`bctl status` with no subcommand is still the terminal-status call it always was.

**MCP:** `status_set {key, text, title?, tone?, click?}`, `status_clear {key}` and `status_list` (from
`bctl mcp`). **Capability:** `bctl capabilities` reports the `status.items` feature when the host's
session server supports it.

## Configured items: Settings › Add-ons

Each configured command has:

- a label, shown before its output;
- the command, one line;
- the host it runs on: this computer, or a host the window is connected to;
- when it runs: every N seconds (at least 2), or only when you click the item;
- a timeout in seconds. The default is 10 and the maximum is 120.

A command's switch turns it off on its host without forgetting it: the host keeps that (the `off` line of `addons.kdl`,
[add-ons](addons.md)), so every window and the phone agree.

The list is stored in the settings the app already keeps (the `ui:pref` key `statusBar.commands`), so it is still
there after a reload. A configured item's id stays the same when you edit it, so an edit replaces the item where it
is on the bar.

The bar shows configured items in the order of the list. To change it, open a command's row and use **Move left on the
bar** / **Move right on the bar**. The new order is saved with the list. The
host takes each item's place from the list it is sent, so reordering moves the items without running any command
again.

The host's session server runs the command:

- **No shell profile.** The command runs with `/bin/sh -c`, or `cmd.exe /d /s /c` on Windows. Stdin is closed, the
  working directory is your home directory, and `NO_COLOR=1` and `TERM=dumb` are set.
- **Text.** The item shows the last non-empty line of stdout. Escape sequences are removed, and only the last
  redraw of a `\r` progress line is kept. A successful run has no tone, and its tooltip shows the command.
- **Errors.** A non-zero exit, a timeout, a command that could not start, empty output, or output over 64 KB shows
  in the `warn` tone. The tooltip says what happened and shows the last lines of stderr. The item still shows the
  last line of stdout if there was one.
- **Runs never overlap.** If the previous run is still going when the next one is due, that tick is skipped.
  Clicking an item that is running does nothing. A run that passes its timeout is stopped, together with every
  process it started.
- **Clicking runs it again.** A click runs the command now. A click-only item shows just its label until you click it.
- **Only while connected.** A host runs only the commands it was given by a window that is still connected to it.
  When the last such window disconnects, the host stops the commands and removes their items. When the link comes
  back, the window sends the commands again. A host that is not connected runs nothing.
- **Only the desktop window sets them.** `status.configure` is accepted only from the desktop window on this
  computer. A terminal, `bctl`, or a remote window (a paired phone) is refused with `not-window`. Any window
  can click an item to run it again.

## On the bar

The bar shows items from every connected host, this computer's first. When the items come from more than one host,
each item starts with its host's name. The items share the space the bar has left. Each one is shortened with an
ellipsis when needed, and its tooltip always has the whole text, the `--title`, and what clicking does. Items that
do not fit go into a **+N** menu at the end.

## Where it is implemented

| Piece | Where |
|---|---|
| Text rules (key, one line, last line, escapes, bounds) | `SessionServer/StatusItems/StatusItemText.cs` |
| The items, their owners, the limits, ordering | `StatusItemStore` |
| Configured runs (schedule, no overlap, timeout, what a run shows) | `StatusCommandRunner` |
| `status.set` / `clear` / `list` / `configure` / `run`, the `status.changed` broadcast | `StatusRpcHandler` |
| GUI relay (`status:list`, `status:configure`, `status:run`; `status.changed` → `status:changed`) | `App/Handlers/StatusMessageHandler.cs`, `SmHandler` |
| The window's copy of every host's items, and sending the configured commands | `lib/stores/status-items.svelte.ts`, `status-items-wiring.ts` |
| The configured list (persisted) | `lib/stores/status-commands.svelte.ts` |
| The bar and the +N menu | `lib/components/StatusItems.svelte` (in `StatusBar.svelte`) |
| Settings page | `lib/components/settings/AddonsSettings.svelte` (form: `StatusCommandFields.svelte`) |
| CLI and MCP | `tools/bctl/status_items.go` |

The session server makes every decision: whose item it is, what its text is, whether a run happened and what it
shows, and what a click does (`clickAction`: `run`, `focus` or `rerun`). The window only shows the items and carries
out the click. `status.changed` always carries the host's whole list, which is bounded, together with the daemon's
instance id, so a window replaces its copy and never has to merge one.
