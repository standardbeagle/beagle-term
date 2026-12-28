# Status-bar items

The status bar can carry your own items beside the built-in ones. The session server also adds
an item when an add-on is not running as it should; clicking it opens Settings › Add-ons
(click action `addons`). Your own items come from two places:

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

## Rich items

When `bctl capabilities` reports the `status.items.rich` feature, a pushed item can carry more than its line. Every
part is optional. `<text>` stays required: it is what an older window shows, so a rich item degrades to a plain one.

```
bctl status set <key> <text> [--icon <glyph>] [--short <text>] [--long <text>] [--meter <v>[/<max>]]
                             [--rich <json | @file | ->]
```

| Part | What the bar does with it | Bounds |
|---|---|---|
| `icon` | Shown before the text. | One or two characters: a symbol or an emoji. |
| `short`, `long` | The bar shows `long` when the item has room for it, `<text>` when that fits, and `short` when it does not. The **+N** menu shows `long`. | 24 and 160 characters, cleaned like `<text>`. |
| `meter` | A small bar after the icon, `value` out of `max`, filled in the item's tone. | `max` > 0 (default 1); `value` is clamped to 0..max. |
| `segments` | Shown in place of the text: one button per segment, each with its own tone dot, icon, meter, tooltip (`title`) and click. A segment's `click` runs in a new terminal like `--click`; a segment without one does what the item's click does. | At most 6; `text` 40 characters, required. |
| `tooltip` | A formatted card in place of the plain tooltip: the item's line as its heading, then sections of a `heading`, `rows` of `label` / `value` / `meter` / `tone`, and a muted `note`, then what a click does. | 8 sections, 12 rows each, 40 in all; heading 80, label 40, value 120, note 300 characters. |

`--rich` takes any of these as one JSON object (inline, `@file`, or `-` for stdin); `--icon`, `--short`, `--long` and
`--meter` win over the same part in it.

```sh
bctl status set usage '✻ 0% ◎ 86%' --rich '{
  "segments": [
    {"text": "✻ 0%", "tone": "bad", "title": "alice: out in ~3h", "click": "ai-usage --open alice"},
    {"text": "◎ 86%"}
  ],
  "tooltip": [
    {"heading": "10 accounts on 7 hosts · 2 low"},
    {"heading": "✻ Claude · alice", "rows": [{"label": "week", "value": "0% left · resets in 4d", "tone": "bad",
      "meter": {"value": 100, "max": 100}}], "note": "out in ~3h at 12%/h"}
  ]
}'
```

The session server checks every part: a malformed one refuses the whole `set` with `bad-rich` and names the field
(`segments[0].click`). Every string is cleaned with the same rules as `<text>` (escapes and control characters
removed, one line, bounded), and the window renders all of it as text, never as markup. An empty tooltip section is
dropped. Setting the same rich item again changes nothing, as for a plain one.

The card follows the app's type scale: the heading line in bold, section headings in semi-bold, labels and notes in
the muted colour, values in tabular numbers so they line up, a maximum width with wrapping. Like the bar, it marks a
tone with a dot or a meter's fill, never with coloured text. It opens on hover (after a short delay) or keyboard focus,
closes on leave, blur or Escape, and takes no focus itself. An item with a card has no native tooltip, so the two never
show together; its accessible name still has the whole text, the `--title` and what a click does.

**MCP:** `status_set {key, text, title?, tone?, click?, icon?, short?, long?, meter?, segments?, tooltip?}`, `status_clear {key}` and `status_list` (from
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
| Rich parts: checks and bounds | `SessionServer/StatusItems/StatusItemRich.cs` |
| The bar and the +N menu | `lib/components/StatusItems.svelte` (in `StatusBar.svelte`) |
| The structured tooltip | `lib/components/StatusCard.svelte` |
| Settings page | `lib/components/settings/AddonsSettings.svelte` (form: `StatusCommandFields.svelte`) |
| CLI and MCP | `tools/bctl/status_items.go` |

The session server makes every decision: whose item it is, what its text is, whether a run happened and what it
shows, and what a click does (`clickAction`: `run`, `focus`, `rerun` or `addons`, which opens Settings > Add-ons).
The window only shows the items and carries out the click. `status.changed` always carries the host's whole list,
which is bounded, together with the daemon's instance id, so a window replaces its copy and never has to merge one.
A server that was replaced (a live upgrade) has a new instance id: the window drops the items of the one before it
on that host. Pushed items move to the new server with their terminals, with the time they were last set, so the new
list has them at once (docs/design/live-upgrade.md §4). An item whose terminal does not move goes.
