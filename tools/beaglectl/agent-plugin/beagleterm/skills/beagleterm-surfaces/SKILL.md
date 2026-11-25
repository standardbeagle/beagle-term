---
name: beagleterm-surfaces
description: Show the user something richer than terminal text beside your BeagleTerm terminal - a pinned progress note, a plan to approve, a table, a chart, a form, or a full HTML page - and get their answer back, with the note_pin, surface_post, surface_update, surface_close, surface_ask and surface_wait_event MCP tools. Use when asking for approval or a choice, showing results as a table or chart, or keeping a status note visible.
---

# Surfaces

A surface is something you post for the BeagleTerm window to draw beside your terminal. You own it
(you are the terminal you run in: BEAGLE_PROCESS_ID / TMUX_PANE), you choose its `id`, and posting
the same id again replaces it in place. It lives as long as your process. A pinned one stays after
you exit, read-only, until the user dismisses it. Nothing you post runs anything on its own: every
action needs the user to press it.

## Keep a status visible

`note_pin` pins a short markdown note above your output, collapsed to one line:

    note_pin {markdown: "**3/5** suites green; running e2e"}

Call it again to update it. Use a different `id` for a second note.

## Ask and wait for the answer

`surface_ask` posts the question, waits up to `wait_seconds` (default and max 600), and returns
`{answer, values}`. The answer is the pressed action's id, `dismissed`, or `timeout`.

    surface_ask {id: "plan", title: "Ship the migration?", markdown: "## Plan\n1. ..."}
    -> {"answer": "approve"}       # Approve / Request changes when you give no actions

For a choice, give one action per option. For free text, use a form; its fields come back in `values`:

    surface_ask {id: "naming", kind: "form", title: "Name the flag",
      data: {markdown: "Pick a name", fields: [{name: "flag", label: "Flag", type: "text"},
             {name: "why", type: "textarea"}]},
      actions: [{id: "ok", label: "Use it", style: "primary"}]}

On `timeout` the question stays up, and `surface_wait_event {surface_id: "plan", wait_seconds: 600}`
keeps waiting. Close it with `surface_close` once it is answered and no longer useful.

## Show results

`surface_post {id, kind, data, title?, placement?, actions?}`. `placement` is `panel` (the default,
above your output), `pinned`, `overlay` or `inline`. The `data` shape depends on the kind:

| kind | data |
|---|---|
| markdown | `{markdown}`; raw HTML shows as text and images are not loaded |
| table | `{columns: [{key, label}], rows: [{...}]}`, up to 500 rows shown |
| chart | `{type: line or bar or area, x: {label}, y: {label}, series: [{name, points: [[x, y], ...]}]}`; a string x is a category |
| list | `{items: [{id, label, detail?, badge?}]}` |
| progress | `{value, max?, label?}` |
| form | `{fields: [{name, label?, type: text or textarea or select or checkbox or number, options?, value?}], markdown?}` |
| frame | `{html}`: a full HTML page in a sandbox |

`surface_update {id, data?, title?, state?: fresh or stale, actions?}` changes only what you pass. Mark
results `stale` while you recompute rather than deleting them.

## Actions

Each action is `{id, label, key?, style?: primary or danger, effect?}`. The effect decides what a press does:

- `{type: "event"}` (the default): the press comes back to you through `surface_wait_event` or `surface_ask`.
- `{type: "open", target: "https://..."}`: opens the page for the user. The host's localhost ports are forwarded.
- `{type: "command", command: "git push"}`: shows the line, and if the user agrees, types it into
  your terminal without pressing Enter. One line, up to 1024 characters.

## HTML pages (frame)

A frame runs your page in an iframe with no network access (no fetch, no remote images, scripts or
fonts) and no access to the window. Inline `<script>` and `<style>` work, as do `data:` images. From the page:

    window.beagle.action("approve", {rows: [1, 4]})   // an event back to you, like a button press
    window.beagle.onData((data) => render(data))      // the latest data, again on every surface_update
    window.beagle.data                                 // the latest data now

Everything in `data` except `html` reaches the page. To change the page without reloading it, update
the other fields; a new `html` reloads it. Pages are capped at 512 KiB and every other kind at 64 KiB.

## Limits

Up to 32 surfaces per process, 5 posts a second (bursts of 20), and 64 queued events. A refusal says
why, for example `too-large`, `too-many`, `rate-limited` or `bad-data`. Fix the request rather than
retrying it unchanged.
