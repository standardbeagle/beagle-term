---
name: beagleterm-notices
description: Post status updates, finished reports, direct answers, "your action needed" and questions with options to the project's notice queue in the BeagleTerm window, where the user sees them per project instead of losing them in a terminal's scrollback, and answers a question in place with the answer coming straight back to you - with the notice_post, notice_wait and notice_list MCP tools or beaglectl notice post|list|withdraw|wait. Use when you finish or make progress on long work, answer something the user asked, produce a report, need the user to do something (approve, sign in, look at a failure), or need them to decide between options.
---

# Notices

Your terminal's output scrolls away, and the user is often looking at another terminal or another
desktop. A notice is posted to the project's notice queue in the BeagleTerm window, listed per
project with who posted it and whether the user has read it. Post there whatever the user must not
miss; keep writing your normal output too.

You are the terminal you run in (the daemon knows it from `BEAGLE_PROCESS_TOKEN`; outside a
BeagleTerm terminal you cannot post). The project is the one your working directory is in, unless
you name one (a project key, name or path).

A notice and a question are one thing in BeagleTerm: a post. Whatever you post - a status, a
question with options, a surface you wait on with `surface_ask`, an interview round - lands in the
same queue, is answered by the user in the same card, and its answer comes back to you the same
way. A post that asked is kept after it closes, as the record of what you asked and what the user
answered.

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

## Ask the user a question

The simplest way, and the one that works in any terminal that implements the open Program Question
Protocol (docs/protocols/program-question.md), is `beaglectl ask` (the same program ships as
`program-ask`, named in `$PROGRAM_QUESTION_ASK`). It asks, waits, and prints the answer: the chosen
option ids one per line, then an empty line and the user's own words. Exit 0 answered, 1 dismissed,
2 expired (with `--default`, the default is printed), 3 withdrawn or gone, 4 `--timeout` ran out,
69 the protocol is not here (ask on the terminal instead).

    env=$(beaglectl ask --app deploy --title "Deploy v2.4.1 to which environment?" \
          --option staging=Staging --option prod=Production:live traffic --recommend staging)
    beaglectl ask --title "Release notes?" --text           # prints only their words
    beaglectl ask --title "Proceed?" --confirm --expires 600 --default no   # prints yes or no

Nothing is preselected: the user always makes the choice, and `--default` is only shown ("if you do
not answer within 10 minutes, deploy will use: No") and printed back to you on expiry. For several
questions in one round, pipe the round's JSON to `beaglectl ask --json`.

`beaglectl notice post` with a question below does the same through the protocol when it uses no
BeagleTerm-only flags (project, severity, category, summary, actions); its id is then the round's
`q_…`, and `beaglectl notice wait` waits on it.

Give options and the user picks one in the window, in place;
`--multiple` lets them pick several, `--free-text` adds a box for their own words, and `--ask`
alone asks for their own words only. In the CLI an option is `--option id=label[:detail]`. A
question is kind `action`: it raises attention until it is answered.

    id=$(beaglectl notice post --title "Which database for the cache?" \
         --option pg=Postgres:what prod runs --option sqlite=SQLite --recommend pg --free-text)
    beaglectl notice wait "$id"     # first line: chosen ids ("pg"); after it: their own words

With MCP, pass `question` and wait in the same call, or later with `notice_wait`:

    notice_post {title: "Which database?", question: {options: [{id: "pg", label: "Postgres"},
                 {id: "sqlite", label: "SQLite"}], recommended: "pg", free_text: true}, wait_seconds: 600}
    notice_wait {id: "n-3f2a...", wait_seconds: 600}

An option can carry a preview drawn inside its card, side by side with the others - `preview`
(static HTML: a mockup, a diagram) or `previewMarkdown` (code, a sample), up to 16384 characters each.
Use it whenever the choice is between things the user would rather see than read about:

    notice_post {title: "Where should questions show?", question: {options: [
                   {id: "bar", label: "Top bar", preview: "<div style='...'>? 3 questions</div>"},
                   {id: "inbox", label: "Inbox only", preview: "<div style='...'>Inbox (3)</div>"}],
                 recommended: "bar"}, wait_seconds: 600}

A question with previews is always posted as a notice (the protocol round has no previews).

The answer is `{choices, labels, text, via}`. A wait that runs out returns `timedOut`: wait again;
the answer is kept for you. If the user dismisses the question, the wait says `dismissed`.
`notice_post` asks a plain question (a title, an optional body and key, and `question`, with no
project, severity, category, summary, html or actions) through the Program Question Protocol, exactly
as `beaglectl notice post` does: the reply's `notice.id` is then the round's `q_…` (the round itself
is under `round`), `notice_wait` waits on it the same way, and the answer has the same shape with
`via: "question"`. Anything else, or a terminal without the protocol, posts a notice as before.

A kind-`action` notice that asks in plain words ("Should I squash the commits?") and has no
question gets a reply box; the reply arrives in your mailbox (`message_read`), from
"user (notice reply)". For several connected questions with mockups, use an interview
(beagleterm-interview); its rounds are posts in one thread, answered the same way.

## Read and take back

    beaglectl notice list                      # this project: when, kind, title, from, read/unread
    beaglectl notice list --all --unread --json
    beaglectl notice withdraw --key build      # or --id; only your own notices

`notice_list` returns the same as JSON, including which action the user pressed and each
question's `answer` and `state` (`open`, `answered`, `dismissed`, `withdrawn`). Withdrawing a
question takes back its unanswered answer too.

## Limits

Title 200 characters, summary 200 (one line), body 64 KB, html 1 MB, one of body or html, key 128, category 64, 8 actions,
8 options (label 80, detail 300), an answer's text 4000.
A refusal names its reason (`too-large`, `bad-request`, `no-project`, `ambiguous` with the candidate
projects, `no-identity`): fix the request rather than retrying it unchanged.
