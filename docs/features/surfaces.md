# Surfaces: programs show things beside their terminal, and the user answers

A **surface** is something a program in a BeagleTerm terminal, or the agent of an `/acp` chat, asks the window to draw:
a pinned progress note, a plan to approve, a table, a chart, a form, a list, a progress bar, or a
full HTML page. Surfaces can carry **actions**. When the user presses one, the program hears about
it, so an agent can ask a question and wait for the answer without typing into anyone's prompt.

Agent instructions:
`tools/bctl/agent-plugin/beagleterm/skills/beagleterm-surfaces/SKILL.md`.

## Where it lives

The daemon is the source of truth, as it is for mailboxes. Surfaces are kept **in memory**, so they
survive GUI reloads and reconnects but not a daemon restart.

| Piece | File |
|---|---|
| Store: bounds, rate limit, event queue, waiters | `src/BeagleTerm.SessionServer/Surfaces/SurfaceStore.cs` |
| `surface.*` RPCs and the subscriber broadcast | `src/BeagleTerm.SessionServer/Surfaces/SurfaceRpcHandler.cs` |
| Who owns a surface: a live terminal or a live `/acp` chat | `src/BeagleTerm.SessionServer/Surfaces/SurfaceOwner.cs` |
| Owner exit hook | `ProcessRpcHandler.ProcessGone`, and a chat's `AcpRpcHandler.ChatCallerEnded` → `SurfaceRpcHandler.OnProcessGone` |
| GUI relay (`surface:list`, `surface:action`, `surface:dismiss`) | `src/BeagleTerm/App/Handlers/SurfaceMessageHandler.cs` |
| Broadcast forwarding (`surface.changed` / `surface.removed`) | `src/BeagleTerm/App/Handlers/SmHandler.cs` (router map) |
| Frontend mirror | `src/BeagleTerm.Frontend/src/lib/stores/surfaces.svelte.ts` |
| Drawing | `src/BeagleTerm.Frontend/src/lib/components/surfaces/` (`SurfaceStrip`, `SurfaceCard`, `SurfaceChart`, `SurfaceFrame`) |
| Chart geometry | `src/BeagleTerm.Frontend/src/lib/utils/surface-chart.ts` |
| Strict markdown | `renderSurfaceMarkdown` in `src/BeagleTerm.Frontend/src/lib/utils/markdown.ts` |
| MCP tools | `tools/bctl/surface_mcp.go`, `tools/bctl/widget_mcp.go` (`widget_publish`, `widget_remove`) |
| CLI | `tools/bctl/surface_cli.go` (`bctl surface`), `tools/bctl/widget_cli.go` (`bctl widget publish/remove/list`) |
| Published widget documents: schema, caps, sanitising | `src/BeagleTerm.SessionServer/Surfaces/PublishedWidget.cs` |
| Table rows (plain or typed) | `src/BeagleTerm.Frontend/src/lib/components/surfaces/surface-table.ts` |
| Apps on surfaces | `tools/bctl/docs.go` (`bctl docs`), `tools/bctl/top.go` + `procstat.go` (`bctl top`) |

## The record

    {id, ownerProcessId, emitter{processId,name,paneId}, carrier, kind, title, placement,
     data, actions[{id,label,key,style,effect{type,target,command}}], state, seq, updatedAt, published}

- `id` is the emitter's own (1–64 of `A-Za-z0-9-_.:`). Posting the same id again replaces the
  surface, and its `seq` increases. The frontend never lets a frame with a lower `seq` overwrite one
  with a higher `seq`.
- The **owner** is the daemon process the poster runs in. It is resolved by the daemon from `as`
  (BEAGLE_PROCESS_ID, `%N`) and never taken from the caller. `emitter` is filled in from the same
  resolution.
- `kind` is fixed once posted. A different kind needs a new id.
- `placement`: `panel` (the default), `pinned`, `overlay`, `inline`. In a terminal pane, the strip above
  the output shows `pinned` notes collapsed to a line; a pinned page is a button there that opens it in the panel. `panel` surfaces appear as pane tabs
  (`PaneTabs`). On hosts that support posts, interviews and other surfaces awaiting an answer appear
  in the post column regardless of placement; the terminal's title bar has a small button with a count that opens the post, and no row above the output. On
  hosts without post support, the strip shows interview chips. The strip draws `panel` surfaces only where there is no pane around it.
  Overlay and inline placements are not drawn yet. An interview (`app: "beagle-interview/1"`) is the exception, whatever its placement:
  see Apps below.
- `terminal`: the terminal it is about, `{processId, name}`, when the emitter named another than its own
  (`%N`, process id or name; the daemon finds it, and refuses one it cannot find). An update that does
  not name one keeps it. The card then has a "Go to <name>" button.
- `state`: `fresh`, `stale` (the emitter is recomputing), `closed` (the owner exited; see below).

| kind | required data | notes |
|---|---|---|
| markdown | `markdown` | raw HTML shows as text; no image loads; no heading ids; a `time:` link shows the viewer's own local time |
| table | `rows[]` | `columns[{key,label,align?}]` optional (else the first row's keys); 500 rows drawn. A row is a record of cells, or `{id?, status?, cells}` (what a published widget always is) |
| chart | `series[{name, points}]` | `type` line, area or bar; string x values are categories; 12 series × 2000 points |
| form | `fields[{name, …}]` | text, textarea, select, checkbox, number; the values ride an event action |
| list | `items[]` | `{id, label, detail?, badge?}` |
| progress | — | `{value, max?, label?}` |
| frame | `html` | a full page in a sandbox; see below |

## Carriers

| Carrier | Who | Status |
|---|---|---|
| `mcp` | `bctl mcp` tools (`surface_post`, `surface_update`, `surface_close`, `note_pin`, `surface_ask`, `surface_wait_event`) | done |
| `rpc` | anything speaking JSON-RPC to the daemon (`surface.post {as, carrier:"rpc", …}`), including `bctl surface`, `docs` and `top` | done |
| `osc` | `OSC 1337;BeagleSurface=` | not yet. A frame is refused from it even then. |

## Actions and what a press does

| effect | Carried out by | What happens |
|---|---|---|
| `event` (default) | daemon | queued for the owner; `surface.waitEvent` / `surface_wait_event` / `surface_ask` returns it |
| `open` | GUI | an `http(s)` target opens through the app's page opener (browser or a panel on the desktop the user is on, per the setting), with the host's localhost port forwarded; a path (or `file://`) on the emitter's host opens in the window's viewer through a session on the emitter's host (the one the surface came through, else a PowerShell session there; never a PTY tile, whose session the backend does not serve files through), on the owner's desktop first (`surface-open.ts`); anything else, or a press that fails, is an error on the card |
| `command` | GUI | the exact line is shown, and on agreement it is typed into the owner's terminal **without Enter**; refused (`bad-actions`) from an `/acp` chat, which has none |

`surface.action` refuses a non-event action, because the daemon never runs anything. A frame may raise
an action id it never declared, so a page can define its own buttons. When the user dismisses a
surface, the owner receives a `dismissed` event.

### Files on an answer

The user can attach files to any answer by drop, paste, or the Attach files button. A page needs to declare nothing for it. Files can
arrive without words or a choice.

The program gets `files` with `path`, `name`, `size`, and `type` beside the answer. Each `path` is on the computer the program runs on. In
the raw event, they are in `values.attachedFiles`, a key only the session server can write. Files stay as long as
the program runs, and 30 days after they are last used. See [file transfer](../design/file-transfer.md), section 5.

### A press is kept on the surface

The daemon records the declared `event` button the user pressed on the surface (`chosen: {actionId, at}`), in the step that queues the
event. Every window marks that button, quiets the others and says who was told, also after a reload. A press that did
not arrive is said on the card, and the buttons stay usable.

- Another press is refused (`answer-given`) and tells the emitter nothing. **Change answer** sends `change: true`: one new
  event, and the message about it names the button it replaces. The latest event is the answer. The same button can be sent again that way
  once the emitter heard the first press.
- A post or update that asks something else (kind, title, data or buttons) is a new question: nothing is chosen. So is posting
  the same page after the press was heard, and a new wait. The same page posted before that keeps the press, and so does a
  `surface.update` that changes none of these (`state`, `placement`).
- A button meant to be pressed often (Refresh, Next) works again each time its emitter posts the page in reply, or can be an
  action the frame raises itself.
- An action a frame raises without declaring it is not kept: each one is an event (a page with its own controls).

Modelled in [pressed-button](../states/pressed-button.md).

### An answered page closes itself

The daemon closes a surface two minutes after its answer (`surface.removed {reason: "answered"}`), an interview one hour after its
last redraw between rounds or as finished. Whether its terminal still runs an agent makes no difference. Answered means: submitted
while its emitter waited on it, or one of its declared `event` buttons pressed. What was asked and answered stays as its post; a
press nobody waited for, or a changed answer, gets its post when the page closes, is dismissed, or ends with its terminal.
When its emitter posts the next page under the same id first, that press was a control or one step of several: the emitter heard it, and it gets no post.
An action a frame raises without declaring it is a control, and closes nothing unless its emitter waited on the page.

- It stays when it asks anew: posted with something else, waited on again, or the answer changed (its time starts again).
- It stays when its emitter gives a reason: `keep: "<why>"` on `surface.post` or `surface.update`. The card shows it.
- A page nobody answered stays, and so does a published widget. A page whose buttons are controls gives a reason to be kept.
- A wait on a page that closed this way is refused (`answered-closed`): there is nobody to ask until it is posted again.

Modelled in [answered-page-closes](../states/answered-page-closes.md).

Events are kept until they are heard. An event is written to `posts.db` (`unheard_answers`), with the answer on its
post, before the waiting terminal is woken, so a lost reply, a daemon crash or a live upgrade does not lose it. The states
of an answer are generated from the model that tests them: [answers](../states/answers.md), and
[answer-ack-race](../states/answer-ack-race.md) for an acknowledgement against a wait. On the wire:

- `surface.waitEvent {…, ack: [eventId…]}` acknowledges the ids it names (an empty list is fine) and marks the client as
  one that acknowledges. Its reply has `needsAck: true`, and an event is returned again, with the same `eventId` and in
  the same order, until it is acknowledged. `surface.ack {ids}` acknowledges without waiting.
- Without `ack`, an event counts as heard once the reply is written to the connection.
- Two waits that acknowledge, running at once for one terminal, may both receive an event.
- A wait returns unheard events at once and does not mark the surface as a question again.
- When the event cannot be written, the user's action is refused (`not-saved`) and can be repeated.
- The events and open questions of an agent that ended go to the process that resumes its conversation
  ([process-messaging.md](process-messaging.md), "An agent that is closed and resumed").
- Interview upload parts are kept in memory only. The value of a form field with `type: "password"`/`"secret"`, or
  `secret`, `masked` or `sensitive: true`, reaches the waiting terminal from memory; on disk it is null, and an event read
  back from disk names the field in `withheld`.

`surface_ask` and `interview_ask` return answers to a previous question that nobody had read in `earlier`; they never count
as the answer to the new one.

## Frames

`SurfaceFrame.svelte` draws the page in an `<iframe sandbox="allow-scripts">` that opens one empty page, `/frame.html`
(`public/frame.html`), the same in the window and on the phone. It has an opaque origin: no same-origin APIs, forms, popups or top
navigation. It gets the program's page over a private channel, so nothing is in its address and it needs no cookie and no key. It
carries its own Content-Security-Policy, **before** anything runs:

    default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:;
    font-src data:; media-src data: blob:; connect-src 'none'; frame-src 'none'; form-action 'none'; base-uri 'none'

The web host (`WebRequestPolicy.FramePageHeaders`) and the dev server send the same policy as a header, with
`sandbox allow-scripts` and `frame-ancestors 'self'`, so the page is as closed when it is opened by its address. The app's own
policy stays as it is. The packaged window's resource handler can send no headers; there the frame's `sandbox` and the policy in
the page hold, and the page does nothing in a frame that is not sandboxed.

A policy that appears later in the page can only narrow this one. The page reaches the app through
`window.beagle` only:

- `action(id, values)` raises an event.
- `onData(fn)` and `data` deliver every `data` field except `html`, pushed again on each update.

A page does not refresh itself with a reload: it takes its new values through `onData`, or the program posts a new `html`.

The keyboard is the user's (`frame-focus.ts`; [its model](../states/frame-focus.md)). A page has the focus only after the user went
there: by a press in it, by Tab or F6, or by the button **Go into the page** before the frame, which shows while it has the focus
and is the sure way in for a screen reader. A page that focuses itself loses the focus to where it was and is shut (`inert`): it is
drawn, but nothing in it, a frame of its own included, can keep the focus: when it asks again, it is sent back at once. Tab goes past a shut page; its button leads in. A shut
page takes no press either, so it opens as soon as the pointer moves over it, and the keyboard stays where it is. A press that still
finds it shut (a finger, or a pointer that rested there) leads in and is handed to the page at the place it was made: a button, a link,
a box and a field do what they would have done, and one let go over something else presses neither. A swipe is no press. That press does not come from the browser, so what needs one of those (opening a list of
choices, dragging a slider) takes a second one. Turning the wheel over it opens it for scrolling. A page that then takes the focus
again is shut again.
A press on the browser's own controls of a film or a sound counts as a press in the page, although the browser does not show it to the page; a click on
the picture plays and pauses.

A page that only calls `focus()` or `select()` is as a rule not shut at all, and costs the user no key: once they have pressed in it,
such a call does nothing while they are elsewhere in the window, except in the half second after a press in the page. Unless they had just pressed in it, it does nothing either in the half second after they left the page or the
whole app, so a page that closes a menu at that moment does not get its focus back to the button. The same holds for calls that move the
focus besides doing something else: while the user is elsewhere, a dialog or a menu (`popover`) opens and closes, a label or a menu's button
takes the page's own `click()`, and `reportValidity()` gives its answer, all without moving the focus. `reportValidity()` then shows no
message at the field. A dialog or a menu that opened that way gets the focus when the user goes into the page, unless they do so by a press, which chooses its own place. What follows is for a page that gets the focus all the same, by such a late call or in another way (a frame inside it
takes it, an address that ends in `#field`, or a dialog that closes and was opened from a drawing (SVG)).

Until the window has acted, the page's document lets no key through. That is an instant as a rule, up to 100 ms while the pointer is over
an open page, and up to 250 ms when the browser tells the window nothing (`LOOK_EVERY_MS`). A key pressed in that time is not lost: the
document tells the window which one it was, over a channel the page's own code has no part in, and the window types it where the user was,
once and in order. Keys pressed right after it wait until the page's document has said that it let go of the focus, half a second at most
(`LET_GO_MS`). This holds for what types text, Enter and Backspace, in a terminal and in a field. An arrow or another key that moves, a
key with Ctrl, Alt or Meta, Shift+Enter, one pressed on a button, one the user pressed on the way into the page, and one a busy page tells of too late are not given
back: a line at the page says that a key was lost.
Two things it does not cover: a frame inside the page can hear such a key, and text composed with an input method (IME) cannot be
held back. The window cannot tell a press in a frame inside the page from that frame's own doing, so a press there can shut the page,
and moving the pointer opens it again: **Go into the page** is the sure way to a field in such a frame. Once the user is in a page, Tab is the page's, as in any browser: one that keeps it is left with a press elsewhere.

The window accepts a message only in the shapes `readFrameMessage` knows. Actions are rate-limited to a burst of 5, then 2 a second, and
`values` are bounded as the daemon bounds them. A new `html` with a script or a document-level tag loads the page anew, any other is
put into it in place. Any other change is pushed to it.

## Pages

A report or a design is a whole HTML document with its pictures. It is shown in the panel: as a notice's page (`notice_post`,
where the question is beside it), as a frame surface, or beside an interview's questions (`data.report`). No server and no
address is involved, and the frame above is its only sandbox.

**In.** A program names a file: `--html-file`, or `html_file` in MCP. `bctl` puts the pictures the page names by relative path into it,
says which it did not find, and sends it in parts, so that nothing else on the connection waits behind it:

    page.begin {bytes, sha256}         → {page, partBytes, maxBytes}
    page.part  {page, offset, data}    → {received, done}               data: base64, in order
    surface.post | surface.update | post.post {…, page}                 the upload, instead of html

An upload belongs to its connection and is used once. It goes with that connection, or after a minute without a part.
A `surface.update` with `data` and no page keeps the page that is up.

**Out.** `surface.list` / `surface.subscribe`, `post.get` and `notice.get` take `pages: true`: a page over 64 KiB is then named
(`page {hash, bytes}`) instead of carried, and the window reads it with `page.read {hash, offset}` → `{hash, offset, bytes, data}`.
A client that does not ask gets the page whole, as before. The name is the page's SHA-256, so a window never puts parts of two
pages together: a replaced page is refused (`no-page`) and the window reads the new one. The states are generated from the model
that tests them: [page-read](../states/page-read.md).

**Its room** (`page-room.ts`, `notice-placement.ts`). The window's panel is beside the terminals, or a sheet over them where the area is
under 640 px wide; it is never above a terminal, and as a sheet it does not open by itself, not for what was open the last time either. A page is as high as its content, so the box
around it (the panel, a pane, the whole window) has the one scrollbar. `vh` in its styles means the window, not the page's own height.
A page that is too wide first gets a wider panel, as far as the terminals stay usable; then its long words may break; then it is drawn
smaller. The user drags the panel's edge (or uses the arrow keys on it) to any width up to 160 px short of the area; a double click
fits it to its content again. The width is remembered per window. The page follows the edge at once, the terminals once, when it is let go.

The page may share the window's thread, so what `frame.html` does to a large page holds the whole window. It reads the size of every
table and code block first and changes them after that, as each change between two reads has the whole page laid out again; one that
scrolls by itself is left so while the page gets narrower; and what
comes in numbers (pictures, the steps of a drag) is measured together, at most a third of the time. What is left is the browser's own
layout of the page. A page is drawn up to 10,000,000 px high; several MB of text take about 2,000,000.

The panel's top is dragged like the bar of any other panel: what it shows becomes a pane, a card on the dock or a process of
another desktop, and **Back to the side panel** returns it. **To a pane** does the same from the keyboard. Closing such a pane
answers and dismisses nothing.

**Kept.** A notice's page is in `posts.db` with its post, and is kept when the question is answered or dismissed. A surface's page over
64 KB is there too, for as long as the surface is up or a question shows it, and is read when somebody opens it; a smaller one is in
memory with its surface, and so is one that could not be saved. A page whose text is gone from the file says "That page is no longer
on this host"; its question can still be answered. States: [surface-page](../states/surface-page.md).

**In the window** (`PageReader.svelte`; the phone uses it too, in the whole screen). A whole document gets find (Ctrl+F), text size,
the whole window (Escape goes back), a press on a picture to enlarge it, and Save, which writes the page as a file to print or send. The place in it is
kept for the last 60 pages, through an update, a close and a reload. A whole
document keeps a browser's own defaults; a fragment takes the panel's font size and colours. A self-contained `.html`
file opened in the viewer is drawn the same way; one that loads other files is served ([serve](serve.md)).

## Bounds (refused, never silently dropped)

| Limit | Value | Refusal reason |
|---|---|---|
| Payload | 64 KiB (frame 512 KiB, published widget 256 KiB) | `too-large` |
| Page sent in parts | 16 MiB, parts of 256 KiB | `too-large`, `bad-part`, `bad-offset`, `bad-page` |
| Pages being sent | 2 per connection, 64 MiB together | `too-many`, `busy` |
| Surfaces per owner | 32 | `too-many` |
| Store total | 48 MiB | `store-full` |
| Posts per owner | 5/s, burst 20 | `rate-limited` |
| Actions per surface | 16 | `bad-actions` |
| Queued events per owner | 64 | `queue-full` |
| Unheard events on disk, all owners | 2000, 16 MiB; events of ended terminals go first, logged | `queue-full` |
| Event values | 16 KiB | `too-large` |
| `waitMs` | 600 000 | — |
| Command effect | one line, ≤ 1024 chars | `bad-actions` |

Every refusal is an `InvalidParams` reply with `{reason}`. The GUI relay passes the reason on as
`code`. A daemon from before surfaces answers `-32601`, which the relay reports as `unsupported`; the
frontend treats that host as having no surfaces.

## Published widgets

A **published widget** is a named table, list or chart another program keeps in the window and
republishes as its data changes — agnt's incident list, proxy table and process table. It is a
surface, not a second system: the same store, owner rule, bounds, broadcast, placement (`panel`,
above the publisher's terminal output, so on its desktop or its dock card) and card. What publishing
adds is a **typed document** and a **lifetime past the publisher**.

    surface.publish {as?, name, document, carrier?}   → {surface}     (bctl widget publish, widget_publish)
    surface.close   {as?, id: name}                   → {closed}      (bctl widget remove, widget_remove)
    surface.list                                       → published: true on each widget (bctl widget list)

The **name** is the surface id (`A-Za-z0-9-_.:`, ≤ 64). Publishing it again replaces the record in
place: `seq` rises, the window gets one `surface.changed` for the same key and no removal, and the
card keeps its DOM — rows are keyed by their `id`, so a row that stays is updated rather than
redrawn. The **owner** is the process the caller's token proves (security requirement 6): a
token-less caller is `no-identity`, a claimed `as` for another process is `not-you`, and another
terminal publishing the same name gets its own widget beside yours. A name already used by an
ordinary surface of the same owner is `name-taken`, and `surface.post` / `surface.update` cannot
overwrite a published one (`published`) — so the stored data is always a document the daemon
accepted.

The **document** (`PublishedWidget.Sanitize`) is validated against one schema per kind and rebuilt
from what was accepted; anything else is refused as `bad-document` with a message naming the row,
column or field:

| kind | document | caps |
|---|---|---|
| table | `columns[{key, label?, align?: left/right/center}]` (or key strings), `rows[{id?, status?, cells{key: value}, sort?{key: number}}]` | 1–24 columns, 500 rows |
| list | `items[{id?, label, detail?, badge?, status?}]` | 500 items |
| chart | `type: line/area/bar`, `x?{label}`, `y?{label}`, `series[{name, points[[x, y] or {x, y}]}]` | 1–12 series × 2000 points |

All kinds take `title` (≤ 200), `caption` (≤ 500) and `actions` (the surface action list, its own
bounds). If present, `status` must be `ok`, `info`, `warn`, `error`, or `muted`; any other value is refused. `sort` gives the
numeric value to sort a cell by when its text would sort incorrectly ("1.2 MB", a date). If a table has at least one such
value, click a column heading to sort the rows. Cells are strings,
finite numbers, booleans or null; an object or array cell is refused, a cell no column shows is
dropped. Text loses control characters (newlines and tabs become spaces) and is cut to length
(cells and details 500, labels 80). Row ids are 1–128 printable characters and unique within the
document. Unknown fields at every level are dropped. Array lengths are checked before anything is
built, and the rebuilt document is held to `SurfaceStore.MaxPublishedBytes` (256 KiB, `too-large`)
inside the store's 8 MiB total. The window only draws it (`SurfaceCard`, `surface-table.ts`).

When the publisher exits, the widget is kept as an **ended** record (`state: "closed"`, no actions),
like a pin: still drawn where its terminal is, and listed in the rail's "Ended" section once the
terminal is gone. Ended records are bounded together — `MaxEnded` (64), `EndedTtl` (24h), oldest
first, each removal logged and announced — and anyone may close a gone owner's widget.

**A table can wait for ticked rows:** `surface.publish {pick: true}` (used by `bctl widget pick`, which
[`tbl -PassThru`](tbl.md) runs) adds a tick to each row and a *Use ticked rows* button. The program waits for the ticked
rows with `surface.waitPick`. See [tbl-pick](../states/tbl-pick.md) for how a wait stays active and how it ends.

**Why a layer over surfaces and not a new verb.** Everything item 9 asked for but the typed document
and the lifetime already existed for surfaces and was already token-proven, bounded, broadcast and
drawn. A separate `widget.*` store would have duplicated the owner rule, the window subscription, the
ended-record bounds and the renderer, and the two would drift. The CLI keeps the name a publisher
looks for (`bctl widget publish`), and `bctl widget <id>` still reads a drawn widget's data
from the window.

**Links.** The page cannot open anything itself. When the user follows a link in it (click, middle click, Enter), the frame hands the address
to the window: `http(s)` opens in the user's browser or a browser panel as their setting says (a middle click: always their browser), with the
host's localhost port forwarded, and `mailto:` and `tel:` in the app for it. A localhost page that cannot be brought here is not opened. The page stays where it is, and a line under it
says which address was opened. Any other address, a relative one included, is not opened, and the line says why. `#part` scrolls, a
`javascript:` link does not run and the line says so (give the page a button), and a link whose click the page cancels stays the page's. A
click made by the page's script opens nothing (`page-links.ts`). On the phone a link opens in the phone's browser; one to a host's own
`localhost` opens the link sheet over the page, which offers to open it on the computer.

## Lifetime

- A chat (`/acp`, `/claude`) has no pane with tabs: its panels are cards above its transcript, with its pinned notes.
- The owner is a terminal or an `/acp` chat ([its identity](acp-mcp-servers.md#the-chats-identity)). A chat ends when it is
  closed or its agent exits. A surface that arrives as its owner ends is refused (`owner-gone`) and not left up.
- When the owner exits, its unpinned surfaces are removed (`surface.removed {reason:"owner-exited"}`).
  Pinned ones and published widgets stay as `state:"closed"` with no actions until the user dismisses them. Queued events
  leave the queue and any waiter is woken; the ones on disk stay there until the room is needed.
- A window subscribes to every host it is connected to with `surface.list {subscribe:true}`, whether or not it has
  a tab there (`host:linked`, AGENTS.md "A window hears every host it is connected to"). A client's subscription
  ends with its connection. On reconnect the GUI re-lists rather than trusting what it held.

## Reviews: what waits on the user, and the archive of what was answered

A **review** is a surface its emitter is waiting on: `surface.waitEvent {surfaceId, waitMs>0}` on a
live surface marks it `review: {state:"pending", since, cwd, repo}` (`SurfaceRpcHandler.HandleWaitEvent`).
`surface_ask`, `bctl surface ask`, interviews and `bctl docs` all wait this way, so they
are all reviews. A surface nobody waits on — a pinned note, a progress bar — is not one. Consent
questions the daemon posts itself are not reviews either. `since` is the first wait, kept across
retried waits. `cwd` and `repo` are the asking terminal's (its pane's cwd, else its launch
directory). The repo is resolved through the daemon's `RepoIdentityCache`, so a review files under
the same project key the Projects lens uses.

The daemon decides when a review ends and files it in its **archive** (`ReviewArchive`):

| What happened | Outcome | Who |
|---|---|---|
| the user pressed an action (not `partial`) | `submitted`, with the action and values | `surface.action` |
| the user closed it (`by:"user"`) | `dismissed` | `surface.close` |
| the emitter closed it, or its terminal exited | `withdrawn` | `surface.close`, `OnProcessGone` |

**Submit does not delete.** The surface stays in the store as `review.state:"submitted"`. The window
leaves it off the strip. The emitter's event is unchanged. If the emitter then posts or updates the
surface again, for example an interview's "thinking…" or its next round, the submitted mark is
cleared, so the surface shows again. The next wait makes it pending again, and each answered round
is its own archive entry. An interview's upload chunks are sent with `partial:true` and do not
count as an answer.

**First answer wins.** An answered review takes no second answer until its emitter posts it or waits on it
again. The daemon decides it in `AnswerDelivery.Deliver`, the one path of a button (`surface.action`), the
post (`post.answer`) and an answer that was kept while the host was away: whether it has its answer is asked,
and recorded, under the lock that queues the answer. The later one is refused with `reason: "answered"` and
where the first was given, and the program hears nothing of it. The window and the phone then show the answer
that was given. Each order of two answers is in `tests/Statewalk/models/answer-twice-race.kdl`. A surface
nobody waits on keeps its press too ([below](#a-press-is-kept-on-the-surface)).

**Dismissing archives.** A user's dismiss of a pending review is filed as `dismissed`, so the
archive shows that a question was put and turned down. Closing a surface that was never pending
files nothing.

**Storage and bounds.** The archive lives in `reviews.db` in the daemon's data directory, on the host
that ran the asking terminal. It uses SQLite in WAL mode, `synchronous=NORMAL` and no pooling. A
frame's `data.html` is stored once per distinct page (SHA-256), so an interview's rounds share one
copy of the page.

The archive holds at most 1000 entries and 64 MB. Over either limit, the oldest entries go first,
never the one being added. Each eviction is logged and announced as `surface.archiveRemoved
{archiveIds, reason:"over-cap"}`. **Nothing is removed by age:** an answer is the record of a
decision, and a count-and-byte bound already caps the file.

Writes check `DiskSpaceGuard` first. If the file cannot be opened, the archive runs in memory, logs
why and leaves the file untouched. A write that fails keeps the entry in memory as `saved:false`.
The window shows "not saved" for it rather than losing it silently.

**Wire.**
- `surface.archiveList {limit?}` → `{entries, persistent, maxEntries}`. The entries are newest first and carry no `data`.
- `surface.archiveGet {archiveId}` → `{entry}`, with `data` and its page put back. An unknown id is refused as `no-review`.
- `surface.archived {entry}` and `surface.archiveRemoved` broadcast to subscribers. The GUI relays them host-wide as `surface:archived` / `surface:archiveRemoved`.
- `surface:listArchive` / `surface:getArchived` are the window's relays.
- From an agent: `bctl surface list --archived` and `bctl surface archived <id>`.

**In the window.**
- Pressing the way to a terminal (its rail row, its Inbox card, its dock card) opens its oldest question beside it.
- The **Inbox** lists each pending review under "Needs you": the title, "waiting for your answer", who asked, the desktop and project, and since when.
- The **Projects** lens ends with **Reviews**, grouped by project key (else by folder). Each group shows its pending reviews and an "Archive" fold, newest first.
- A pending row brings the asking desktop forward and focuses the panel. The panel expands, scrolls into view and flashes. The focus request is held in the surfaces store, so a card that mounts later still answers it.
- An archived row opens an inline read-only view. It shows the question (a closed card with no actions; a frame page is there to read and its actions do nothing, and an interview shows its question list) and the answer, relabelled by field label, question title and option label.
- The archive is re-read from each host on every connect, so it survives a reload and a daemon restart.

## Apps

- `bctl docs`: reviewing plans. `review <file>` posts the doc as a form (Approve / Request
  changes, comment), with its fenced `chart` and `html` blocks as chart and frame surfaces beside it,
  and writes the verdict into the doc's Status line (bold, plain or front-matter spelling kept) and
  the comment under `## Review notes`. Exit 0 approved, 3 changes requested, 2 dismissed, 124 timeout.
  `list` prints the index, and the bare command browses (an index table and a picker).
- `bctl top`: `process.listActivity` (which carries `pid` and `startedAt` for this) plus `/proc`
  on the daemon's host. It shows the CPU and memory of each terminal's process tree, the deepest
  process's cwd, the git working tree and branch read from `.git`, and the listening ports from
  `/proc/net/tcp{,6}` matched to the tree's socket fds. It posts a table with an Open action per port,
  a CPU line chart and a per-project list, refreshing every `--interval` until the table is
  dismissed. `--once --json` is for agents. On a remote host it shows the daemon's view without
  resources.

- `bctl interview` (MCP `interview_ask`, `interview_summary`, `interview_done`; skill
  `beagleterm-interview`): a back-and-forth with the user. One frame surface (the page is embedded in
  bctl, `interview.html`) holds the whole conversation. Each round is a `surface.update` of its
  data (`round`, `status`, `questions` or `summary`, `history`) under the same `html`, so the page
  re-renders without reloading and keeps what the user is typing. The conversation's state is that
  data, read back with `surface.list` (owner = `BEAGLE_PROCESS_ID`), so a CLI call and an MCP server
  continue the same interview and nothing is kept in bctl. Answers are frame actions (`answer`,
  `end`, `revisit`, `confirm`, `revise`), each carrying the `round` it answers, so a late press from an
  earlier round is skipped rather than taken as the answer to a new one, and the queue is drained
  before a round goes up, as `surface ask` does. bctl resolves option labels, whether the
  recommendation was taken, and one decision line per question. After an answer the page shows
  "thinking" until the next round. While a round waits, the owner process reads as needs-input: the
  daemon counts a `surface.waitEvent` on a surface the process has up as the process waiting on the
  user (`ManagedProcess.BeginUserWait`, with a short grace between long-poll chunks; an answer ends it
  at once), so the window lights the desktop's tab and notifies as it does for any prompt. The page
  draws above the asking terminal, above every live terminal inside a console tile, and above the
  transcript of a /claude chat (whose pipes process is the owner). A rank question drags by the drag handle on the left of each row
  (pointer events, touch included) and takes the user's own items (`added`, ids `added-N`). The question formats are choice, multi, text, confirm, scale,
  rank, pickorder, buckets, statechart, tree, chart and sketch, with a recommendation and a confidence, a note box on every question, "something else" and
  "you decide", and an option `preview` of static HTML put in a shadow root (a frame may not hold
  frames) for comparing mockups side by side. The method comes from Matt Pocock's grilling (ask the
  whole frontier of decisions, recommend each one, facts are the agent's) and mini-ide's summary-confirm.
  What it adds over Theo's and Thariq's HTML pages, which export to the clipboard, is the way back:
  the answers reach the waiting agent on whatever host it runs. The decision log has Copy as Markdown
  for pasting elsewhere.

  **The window draws an interview natively; the page is the fallback.** The surface stays a frame
  with its `html` (any non-window client, and an older window, still shows the page), and its data
  names the app: `app: "beagle-interview/1"`. `SurfaceCard` asks `surface-apps.ts` — the one place
  this is decided, from the data alone, never from the host or transport — whether a native renderer
  takes it: the app must be registered and `accepts(data)` true, which for the interview means every
  question's kind is one this build knows. Otherwise, or if its lazy chunk fails to load, the frame is
  drawn as before. The native renderer (`surfaces/interview/InterviewSurface.svelte`) uses the app's
  theme, touch-sized targets and the shared `SortableList` for every ranking, and answers through
  `surfaces.act` with the same frame actions and the same values the page sends (`round`, `sid`,
  `answers`), so bctl, the daemon and the needs-input attention path are unchanged. Drafts live
  in `interview-state.svelte.ts`, keyed by surface, so a desktop switch keeps a half-answered round.

  **Everything that asks or is to be read is in the window's one panel** (`NoticeColumn`, mounted once around the
  desktops by `NoticeFrame`; state in `stores/notice-column.svelte.ts`, list in `utils/panel-items.ts`; model
  `one-panel`). Questions, interviews, cards and pages of every terminal and host are one list, the chosen one is
  below it, and there is one way to answer. A question that arrives opens the panel by itself and does nothing else:
  the keyboard stays where it is, and an item that is open stays on screen. × closes it in one press and answers
  nothing; the count in the status bar says how many wait, and a press on it (or on ≡ beside it) opens the panel. Pop out puts the same panel over the window, to be
  moved and resized by pointer, touch or arrow keys; it remembers its place and always fits inside the window
  (`utils/floating-rect.ts`). A surface posted with `placement: "overlay"` is shown in the panel too.

  **Snooze** puts any item off: an hour, this evening, tomorrow morning or a picked time, on the reader's own clock
  (`utils/snooze-choices.ts`, `posts/SnoozeControl.svelte`, the same control on the phone). It leaves Needs you and every
  count on every device, stands under "Snoozed" in the Inbox (window and phone) with the time it comes back, and can be
  woken there. The daemon keeps the time with the post (`post.snooze {ids, until}`, `Post.SnoozedUntil`) and brings it
  back as new, also when the time passed while no daemon ran. A correction by its sender does not wake it; answering,
  dismissing, withdrawing and "Mark read" end it. A wait on it goes on, and says `snoozedUntil` each time it is asked
  again. Model [`snoozed-comes-back`](../states/snoozed-comes-back.md).

  **What only the user can do at a place outside BeagleTerm**, while others wait for it (a release to approve on GitHub, a
  sign-in, a permission), stands above everything until it is done: one line of the window's Action bar, and under the
  phone's header (`posts/ErrandBar.svelte`). It says what waits and since when, with one button to the place; several are
  one line with their count, which opens the list. It is an ordinary post with an address (`bctl notice post --errand URL
  [--until TIME]`, `Post.Errand`), counted once under Needs you. Reading, "Mark all read", dismissing and the end of its
  terminal leave it (`PostStore.ErrandWaits`); only Snooze takes it off for a while. The daemon reads once a minute how a
  GitHub run stands, with the user's own `gh`, and takes the line down when its approval was given (a run with several takes one post for each); it never approves
  anything. Where it cannot tell, the line has "It's done". The agent hears how it ended, by its wait or as a message. One that failed or whose time is up says so until it is
  dismissed. Model [`errand-stands`](../states/errand-stands.md).

  An interview is never drawn in a pane. The strip (terminal pane and /claude chat), the process's dock card and the
  Inbox carry a button (`InterviewChip`: "Questions · round 2 · 3 to answer" in the needs-you accent, "Sent — waiting
  for the agent", "the agent is working", "summary to confirm"), and each opens it in the panel with the keyboard;
  closing gives the keyboard back to the button. Drafts stay. On a host from before posts the surface itself is the
  item (`SurfaceCard bare`), with its own Dismiss (`surface:dismiss`); it opens no panel by itself, and the status
  bar counts it. An answer that only stands because it was recommended is counted as "recommended answer chosen", not
  as answered; Send works either way.
  An option `preview` is the one piece of agent HTML it draws: in a frame sandboxed without
  `allow-scripts` and a CSP allowing inline style and `data:` images only — never a shadow root in
  the window's own document, where an `onerror` attribute would run in the app.
  A new question kind plugs in as one component in `interview/kinds/index.ts` plus one `KindLogic`
  entry in `interview-model.ts` (draft, answered, recommendation, wire shape); a test fails when the
  two tables disagree, and bctl may ship a kind first, since an unknown kind falls back to the page.
  Two more kinds: `buckets` (sort items into 2-6 named columns; the answer is `buckets: {id: [ids]}`
  with `labels`, `unplaced` and the user's `added` items) and `pickorder` (choose `min`..`max` of the
  options, then order only those; the answer is the chosen ids in order).

  **Four kinds react to something the agent drew.** `statechart` (states and at most 20 arrows, laid
  out in layers by `statechart-layout.ts` as plain SVG, no graph library; the user confirms it or
  sends `corrections` — rename, remove, add an arrow, flag one wrong), `tree` (a decision tree walked
  one node at a time; the answer is the `path`, and bctl adds `steps`, `complete` and the leaf's
  `outcome`), `chart` (a bar or line chart drawn by `surface-chart.ts`; points or ranges are annotated
  `wrong` / `why` / `note` and the chart gets a `verdict`) and `sketch` (a canvas and a voice
  recording). All four are checked by bctl when the round is posted (`interview_kinds.go`), and
  none takes a `recommended` except `tree`.

  **A sketch's drawing and recording go to the asking host, and are transcribed there.** An action's
  values are capped at 16 KB, so the window sends each file first as `upload` actions —
  `{round, sid, upload, part, parts, kind: sketch|audio, mime, data}`, 12000 base64 characters a part,
  retried while the daemon's per-owner queue is full — and the `answer` then names them
  (`sketch: {upload, bytes, width, height}`, `audio: {upload, bytes, mime, seconds}`). bctl
  assembles them per interview and round, checks every bound before it allocates (declared part
  count against the kind's cap: sketch 1 MiB, audio 2 MiB, 8 MiB and 24 uploads a round; the mime
  allowlist and the file's magic bytes), and writes them owner-only and atomically under
  `interviews/<id>/` in its state directory, keeping the newest 200. The recording is transcribed by
  a local program only — `BEAGLE_TRANSCRIBE`, whisper.cpp with `BEAGLE_WHISPER_MODEL` and ffmpeg,
  `whisper-ctranslate2` or `whisper` — and with none the answer says "transcription unavailable" and
  where the audio is. Nothing is sent to a third-party service. The fallback page has no microphone
  (its frame is sandboxed with `connect-src 'none'`): it sends a downscaled PNG inline
  (`sketch: {png}`) and a typed note. The window's microphone prompt is WebView2's own; a refusal
  falls back to typing.

  **Rounds are sized by the user's attention.** "Send what I've answered" sends a question the user
  has not answered — or not touched: a slider or ranking always holds a value — as `{skipped: true}`;
  bctl returns it in `skipped` for a later round and records no decision.

  **An optional question is never left to do.** `required: false` (or `optional: true`) marks it
  "Optional"; the count, the rail's chip and the phone leave it out, and "Send answers" sends the round
  without it. It goes back as `{leftEmpty: true}` and bctl lists it in `leftEmpty`, never in `skipped`:
  settled, not to be asked again. A last `text` question titled "Anything else…" is optional unless it
  says `required: true`, and an optional last `text` question that is only a title is drawn as the
  round's quiet last field instead of a card (`closingField`). bctl refuses a question field it does not
  know and names the nearest one, since a field dropped in silence left a question required.

  Each answer carries
  `seconds`, the active time on that question (each interaction is credited with the gap before it,
  capped at 45s idle). The result carries `nextRoundHint`: about two minutes of attention at the
  measured pace, capped at what was answered when anything was skipped, clamped to 2-8.

Both `docs` and `top` were run against a local daemon with the GUI's `surface.action` / `surface.close {by:"user"}`
simulated, not yet in the window.

## Not done yet

- The OSC carrier.
- Overlay and inline placements, and moving a surface between placements.
- A `surface` keymap context (action `key`s are shown in tooltips but not bound).
- E2E on WSL and SSH. A local daemon + `bctl mcp` round trip (post, pin, refuse, ask → press →
  answer) has been run by hand. The frontend is covered by unit tests only.
