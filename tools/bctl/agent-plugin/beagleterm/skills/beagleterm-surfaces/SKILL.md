---
name: beagleterm-surfaces
description: Show the user something richer than terminal text beside your BeagleTerm terminal - test results or a report as a table, a chart, progress over time, a pinned status note, a plan or diff summary to approve, a form, or a full HTML page or dashboard - and get their answer back, with the note_pin, surface_post, surface_update, surface_close, surface_ask and surface_wait_event MCP tools or bctl surface; a live table, list or chart a tool keeps up to date (widget_publish, bctl widget publish); and the ready-made apps bctl docs (review a plan) and bctl top (terminals' CPU, memory, ports). Use when you are about to print a markdown table, summarize results, show the user a plan, report progress on long work, render a dashboard, or ask for approval of a document - instead of a wall of markdown in the terminal - or to see what dev processes and servers are running.
---

# Surfaces

A surface is something you post for the BeagleTerm window to draw beside your terminal. You own it
(you are the terminal you run in, which BeagleTerm knows from `BEAGLE_PROCESS_TOKEN`; outside a
BeagleTerm terminal you cannot post), you choose its `id`, and posting
the same id again replaces it in place. It lives as long as your process. A pinned one stays after
you exit, read-only, until the user dismisses it (the window lists them under "Ended"), anyone
closes it (`bctl surface close <id> --owner <processId>`, `surface_close` with `owner`), or it
ages out (BeagleTerm keeps at most 64 of them, for a day). Nothing you post runs anything on its own:
every action needs the user to press it, and only the window can press it — another terminal
cannot answer your question for the user, or post, update or close your surfaces.

## Instead of printing

| Instead of printing... | Post |
|---|---|
| a markdown table of test results | `surface_post {id: "tests", kind: "table", data: {columns: [...], rows: [...]}}`, then `surface_update` as runs finish |
| "Step 3/5 done..." every few minutes | `note_pin {markdown: "**3/5** suites green"}`, called again to update |
| timings or sizes over several runs | `surface_post {id: "timings", kind: "chart", data: {type: "line", series: [...]}}` |
| "Here's the plan - OK to go ahead?" | `surface_ask {title: "Ship the migration?", markdown: plan}` (Approve / Request changes) |
| a report or design page you wrote as HTML | `notice_post {title, html_file, question?}` (beagleterm-notices): it stays in the Inbox |
| a dashboard page you keep updating | `surface_post {id: "dash", html_file: "dash.html"}`, then `surface_update {id, data}` |
| a written report or findings (sections, tables, lists) | `surface_post {id: "report", kind: "markdown", data: {markdown}}`; see "Write a report" below |

A one-off "done" or a single decision is a notice (beagleterm-notices); several decisions are an
interview (beagleterm-interview).

## Keep a status visible

`note_pin` pins a short markdown note above your output, collapsed to one line:

    note_pin {markdown: "**3/5** suites green; running e2e"}

Call it again to update it. Use a different `id` for a second note.

## Ask and wait for the answer

`surface_ask` is for a document to review or approve (a plan, a diff summary) or a form to fill.
The title is the question itself (under ~80 characters), the recommended choice first.

`surface_ask` posts the question, waits up to `wait_seconds` (default and max 600), and returns
`{answer, values}`. The answer is the pressed action's id, `dismissed`, or `timeout`. A markdown body or a form ends with
a field for the user's own words: read `values.comment` with every answer, and `own-words` as the answer means they wrote
and pressed none of your actions. A form whose last field is a textarea already keeps that one; a table, chart, list or
frame has no fields, so put the question in a markdown body or a form when their words matter. Pass `comment: false`
only when you cannot use them.

    surface_ask {id: "plan", title: "Ship the migration?", markdown: "## Plan\n1. ..."}
    -> {"answer": "approve"}       # Approve / Request changes when you give no actions

For a choice inside a review, give one action per option (a standalone choice is a notice question). For free text, use a form; its fields come back in `values`:

    surface_ask {id: "naming", kind: "form", title: "Name the flag",
      data: {markdown: "Pick a name", fields: [{name: "flag", label: "Flag", type: "text"},
             {name: "why", type: "textarea"}]},
      actions: [{id: "ok", label: "Use it", style: "primary"}]}

On `timeout` the question stays up, and `surface_wait_event {surface_id: "plan", wait_seconds: 600}`
keeps waiting.

An answered page closes itself after two minutes (an interview after an hour), also when your agent has ended;
the answer stays in the history. So don't close it, and post again rather than update it later. Posting
it again asks anew, and it stays; a wait on a closed one is refused (`answered-closed`). Only if the user still needs the page itself, or its buttons are controls,
pass `keep: "<why>"` (`--keep`); they see the reason. A page nobody answered stays.

A surface you wait on asks, so it is a post (beagleterm-notices): it is listed in its project's
queue and in the user's inbox until answered, and the user can answer it from the queue's card as
well as from the surface. The answer closes the post and it stays as the record (question and
answer, kept across restarts); so does a dismissal, and a close or exit before the answer marks it
withdrawn. Your answer arrives exactly as before, whichever card the user answered in. Surfaces you
never wait on - a pinned note, progress, a widget, a plain table - are displays, not posts. `bctl surface list --archived` lists the archive (newest first),
`bctl surface archived <archiveId>` prints one entry with what it asked.

## Show results

`surface_post {id, kind, data, title?, placement?, actions?}`. `placement` is `panel` (the default,
above your output; `overlay` is the same), `pinned` or `inline`. Placement applies to displays only: a surface
you wait on is a question, and a question is never drawn among the terminals, whatever placement it
asks for. It is listed in the window's one panel, which opens for it without taking the keyboard, with
your terminal and project named on it; a small "Asks you something" marker on your terminal opens it
too. The call is the same and the answer reaches you the same way. The `data` shape depends on the kind:

| kind | data |
|---|---|
| markdown | `{markdown}`; raw HTML shows as text and images are not loaded; a time is `[19:55 UTC](time:2026-12-23T19:55:00Z)`, shown in each user's own zone |
| table | `{columns: [{key, label}], rows: [{...}]}`, up to 500 rows shown |
| chart | `{type: line, bar, area, scatter or pie, x: {label}, y: {label}, series: [{name, points: [[x, y], ...]}]}`; a string x is a category; a pie draws the first series |
| list | `{items: [{id, label, detail?, badge?}]}` |
| progress | `{value, max?, label?}` |
| form | `{fields: [{name, label?, type: text or textarea or select or checkbox or number, options?, value?}], markdown?}` |
| frame | `{html}`: a full HTML page in a sandbox |
| command | `{command}` or `{line}`: offers a PowerShell command as a parameter form (a tab per parameter set, a field per parameter, the exact line shown as it is filled in); the user runs it in the session they are in, so it lands in their history. `{line}` opens it prefilled from a command line |

`surface_update {id, data?, title?, state?: fresh or stale, actions?}` changes only what you pass. Mark
results `stale` while you recompute rather than deleting them.

## Write a report

A `markdown` surface is set as a document: a proportional font at a readable line length, real
tables with borders and wrapping cells, lists as lists, code in mono. It only looks that way if the
markdown says what it is. Write it for that:

- **Tables are markdown tables** (`| a | b |` with a `|---|---|` row), one fact per cell. Never
  space-align columns, and never put a table in a fenced code block: both render as monospace text
  that runs off the side of the pane.
- **Short sections under `##` headings**, two to four sentences a paragraph.
- **A list is a bulleted list.** "Merged: #251 (x), #252 (y), #253 (z)" is a list of three; write it
  as three bullets.
- **Keep table cells short.** A cell that needs a paragraph belongs in a bullet under the table.
- Code spans and fenced blocks are for commands, paths and output only.

Update a report in place with `surface_update {id, data: {markdown}}`; posting a new id makes a
second copy.

## Publish a live widget (a tool's table, kept up to date)

A published widget is a named table, list or chart your program republishes whenever its data
changes: a dev tool's incidents, proxies or processes. Unlike `surface_post`, the document is typed
and checked by BeagleTerm (unknown fields dropped, text cut to length, cells only strings, numbers,
booleans or null), a refusal says exactly what was wrong, and when your program exits the widget
stays, marked ended, until the user dismisses it (at most 64 kept, for a day). It is yours: another
terminal publishing the same name gets its own widget, never yours.

    bctl widget publish agnt.incidents --json - < incidents.json
    bctl widget publish agnt.procs --file procs.json
    bctl widget remove agnt.incidents
    bctl widget list          # every published widget on this host (JSON)

    widget_publish {name: "agnt.incidents", document: {kind: "table", title: "Incidents", caption: "2 open",
      columns: [{key: "time", label: "Time"}, {key: "msg", label: "Message"}],
      rows: [{id: "inc-1", status: "error", cells: {time: "12:01", msg: "TypeError: x is undefined"}}]}}

| kind | document |
|---|---|
| table | `{columns: [{key, label?, align?}], rows: [{id?, status?, cells: {key: value}}]}`, 24 columns, 500 rows |
| list | `{items: [{id?, label, detail?, badge?, status?}]}`, 500 items |
| chart | `{type: line, area, bar, scatter or pie, x?: {label}, y?: {label}, series: [{name, points: [[x, y], ...]}]}`, 12 series x 2000 points |

Every kind takes `title`, `caption` and `actions` (as below). `status` is `ok`, `info`, `warn`,
`error` or `muted`; give rows an `id` so a republish updates them in place. A document is capped at
256 KiB. Publish the same name again to update it, no faster than a few times a second; publish only
when the data changed.

## Actions

Each action is `{id, label, key?, style?: primary or danger, effect?}`. The effect decides what a press does:

- `{type: "event"}` (the default): the press comes back to you through `surface_wait_event` or `surface_ask`,
  once. The button stays marked; if the user changes their answer you get a second event, and the last one counts. Post a new page to ask again.
- `{type: "open", target: "https://..."}`: opens the page for the user, in their browser or a browser
  panel as their setting says. The host's localhost ports are forwarded.
- `{type: "open", target: "/path/on/your/host.png"}`: a path on YOUR host (WSL or SSH included; absolute,
  `~/`, relative to your terminal's directory, or `file://`) opens in the window's viewer, read on your
  host through a session the window holds there, so the user sees the image, PDF, markdown or code without copying anything over.
  A target that is neither a web page nor a path (`mailto:`, `ftp:`) shows an error on the card.
- `{type: "command", command: "git push"}`: shows the line, and if the user agrees, types it into
  your terminal without pressing Enter. One line, up to 1024 characters.

## HTML pages (frame)

A frame runs your page in an iframe with no network access (no fetch, no remote images, scripts or
fonts) and no access to the window. Inline `<script>` and `<style>` work, as do `data:` images. From the page:

    window.beagle.action("approve", {rows: [1, 4]})   // an event back to you, like a button press
    window.beagle.onData((data) => render(data))      // the latest data, again on every surface_update
    window.beagle.data                                 // the latest data now

Everything in `data` except `html` reaches the page. To change the page without reloading it, update
the other fields; a new page reloads it and keeps the reader's place.

The page is drawn as high as its content, and the user can drag its panel to any width. So no fixed widths, no scroll
boxes of your own, no `100vh`, no `position: fixed`: let columns wrap, and let the panel scroll.

Give a page you have as a file by path: `html_file` on `surface_post`, `surface_update` and `surface_ask`
(`--html-file` in the CLI), up to 16 MB with its pictures. `data: {html}` in the call itself is capped at
512 KiB, and every other kind at 64 KiB. `surface_ask {title, html_file}` shows the page with your choices
and a box for the user's own words under it.

## From a shell, or an agent without MCP

`bctl surface` does the same (`--help` for all flags). `-` reads the text or JSON from stdin:

    bctl surface pin "**3/5** suites green"
    bctl surface post results --kind table --data - < rows.json
    bctl surface ask plan - --choice ship=Ship --choice wait=Wait --comment < plan.md
    # prints the choice id, then the user's words (without --comment they go to stderr); exit 0 answered, 2 dismissed, 124 timed out

## Ready-made apps

- **Plan review**: `bctl docs review docs/plans/x.md` shows the doc with Approve / Request
  changes and a comment box, prints `approved` or `changes-requested` and the comment, and exits
  0 / 3 (2 dismissed, 124 timeout). It writes the verdict into the doc's Status line and the comment
  under `## Review notes` (`--no-write` to leave the file). In the doc, a fenced `chart` block (chart
  data as JSON) and a fenced `html` block are shown beside it as a chart and a page, so write plans
  with them. `bctl docs list --json` is the index (status, date, title, path); `bctl docs`
  lets the user browse and review on their own.
- **Processes and projects**: `bctl top --once --json` gives every terminal with its state, CPU %
  and memory of its whole process tree, project directory, git branch and listening ports. Use it to
  find a dev server's port or a runaway build. `bctl top` shows the same beside your terminal,
  with an Open button per port, until the user dismisses it. Resources need bctl on the
  daemon's host.

## Limits

Up to 32 surfaces per process, 5 posts a second (bursts of 20), and 64 queued events. A refusal says
why, for example `too-large`, `too-many`, `rate-limited` or `bad-data`. Fix the request rather than
retrying it unchanged.
