---
name: beagleterm-notices
description: Post status updates, finished reports, direct answers and "your action needed" to the project's notice queue in the BeagleTerm window, where the user sees them per project instead of losing them in a terminal's scrollback - with the notice_post and notice_list MCP tools or beaglectl notice post|list|withdraw|wait. Use when you finish or make progress on long work, answer something the user asked, produce a report, or need the user to do something (approve, sign in, decide, look at a failure).
---

# Notices

Your terminal's output scrolls away, and the user is often looking at another terminal or another
desktop. A notice is posted to the project's notice queue in the BeagleTerm window, listed per
project with who posted it and whether the user has read it. Post there whatever the user must not
miss; keep writing your normal output too.

You are the terminal you run in (the daemon knows it from `BEAGLE_PROCESS_TOKEN`; outside a
BeagleTerm terminal you cannot post). The project is the one your working directory is in, unless
you name one (a project key, name or path).

## What to post

- **update** (the default): progress and results of long work, a build or test verdict.
- **answer**: a direct reply to a question the user asked you.
- **action**: the user must do something - approve, sign in, choose, fix a credential. Add buttons.

Severity is `info` (default), `warning` or `error`. A category names the source, `<tool>.<kind>`
lowercase (`ci.build`, `kw.verify`).

    notice_post {kind: "answer", title: "Why the deploy failed", body: "The lock on the host was ..."}
    notice_post {kind: "update", key: "e2e", title: "E2E 3/8 batches green", category: "ci.e2e"}

## Title and summary: what the queue shows

The queue in the window's narrow rail and the Inbox never show the body - only a TL;DR row: the
kind, the `title`, who and when. The user clicks it to read the whole notice in a column beside the
terminals. So make the title say what happened, and when one line is not enough give a `summary`
(`--summary`): one line, up to 200 characters, shown under the title in the row. Without a summary
the row shows the title alone.

    notice_post {title: "Gate green", summary: "4012 passed; two known build3 network flakes skipped.", body: "..."}

## A status that updates in place

Give a stable `key`. Posting the same key again replaces your earlier notice instead of adding one,
so a running status stays one line in the queue:

    beaglectl notice post --key build --title "Build: compiling (2/5)"
    beaglectl notice post --key build --title "Build: green" --body "All 4012 tests passed."

## A full report

`body` is markdown, up to 64 KB: headings, lists, tables, task lists, code, math (`$x^2$`, `$$...$$`)
and images from `https:` or `data:image/...` (nothing else loads; raw HTML shows as text). Some fenced
blocks are drawn instead of shown as code - at most 8 diagrams and charts per body, each source up
to 20,000 characters (mermaid) or 32 KB (chart); past that a block stays code with a note, and a
block that cannot be drawn shows the reason above its source.

A mermaid diagram (flowchart, sequence, class, state, gantt, pie, ER, timeline, mindmap...):

    ```mermaid
    sequenceDiagram
      agent->>daemon: notice.post
      daemon-->>window: notice.changed
    ```

A chart, in the same JSON as a `chart` surface or a published widget chart: `type` is line, area,
bar, scatter or pie; a string x is a category; a pie draws the first series, each point a part:

    ```chart
    {"type": "bar", "y": {"label": "ms"},
     "series": [{"name": "p95", "points": [["mon", 120], ["tue", 95]]}]}
    ```

A file tree, drawn with folders that collapse. Write it indented (a trailing `/` marks an empty
folder), or paste `tree` output as it is - fenced or not:

    ```tree
    src/
      app.ts      # entry point
      lib/
        notices.ts
    README.md
    ```

For a whole report page - your own layout, scripts, a diff viewer - write an HTML page and pass it
as `html` (or `html_file`, or `--html report.html`); it opens in the viewer.

    beaglectl notice post --title "Coverage report" --html out/coverage.html

## Ask the user to act

Kind `action` with up to 8 buttons. In the CLI a button is `--action id=label:effect`: split at the
first `=`, then at the first `:` after it, so the label cannot contain `:` and the effect may.
Every press comes back to you (`notice wait`, or `pressed` in `notice_list`). The effect says what
else happens: `event` (the default) nothing more; `open-file:<path>[:<line>]` the window also opens
that file in its viewer, through your terminal's host. `open-panel:<id>` and `command:<command line>`
are carried for you to act on: the window never runs a command for you - run it yourself when you
hear the press.

    id=$(beaglectl notice post --kind action --severity warning --title "Sign in to the registry" \
         --action done=Done --action logs=Show log:open-file:build/push.log:120)
    beaglectl notice wait "$id" --timeout 10m   # prints the pressed action's id; exit 124 on timeout

## Read and take back

    beaglectl notice list                      # this project: when, kind, title, from, read/unread
    beaglectl notice list --all --unread --json
    beaglectl notice withdraw --key build      # or --id; only your own notices

`notice_list` returns the same as JSON, including which action the user pressed.

## Limits

Title 200 characters, summary 200 (one line), body 64 KB, html 1 MB, one of body or html, key 128, category 64, 8 actions.
A refusal names its reason (`too-large`, `bad-request`, `no-project`, `ambiguous` with the candidate
projects, `no-identity`): fix the request rather than retrying it unchanged.
