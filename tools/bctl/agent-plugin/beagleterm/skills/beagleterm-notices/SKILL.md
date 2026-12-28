---
name: beagleterm-notices
description: Tell the user things that must not scroll away - "done", "blocked", "needs you", progress, a finished report or test summary, a direct answer - and ask one decision as a question with options they answer in place, all posted to the project's notice queue in the BeagleTerm window, which shows in the Inbox, on the phone and as attention, with the answer coming straight back to you - notice_post, notice_wait and notice_list MCP tools or bctl notice post|list|withdraw|wait and bctl ask. Use when you are about to report back, summarize results, say you finished or are waiting for the user, ask whether to proceed or which option to take (any reply that would end in "shall I?", "want me to...?" or "which do you prefer?"), or need them to sign in, approve or look at a failure - instead of writing it only in your terminal. Several decisions go to interview_ask.
---

# Notices

Your terminal's output scrolls away, and the user is often looking at another terminal, another
desktop or their phone. A notice is posted to the project's notice queue in the BeagleTerm window,
listed per project with who posted it and whether the user has read it, and raised in the Inbox and
as attention. Post there whatever the user must not miss; keep writing your normal output too.

## Instead of printing

| Instead of ending your turn with... | Post |
|---|---|
| "Done - all 412 tests pass." | `notice_post {key: "gate", title: "Gate green", summary: "412 passed in 3m."}` |
| "Should I also update the docs? (y/n)" | `notice_post {title: "Update the docs too?", question: {options: [{id: "yes", label: "Yes"}, {id: "no", label: "No"}], recommended: "yes"}, wait_seconds: 600}` |
| "I'm blocked: please run `gh auth login`." | `notice_post {kind: "action", demand: "decide", title: "Sign in to GitHub", actions: [{id: "done", label: "Done"}]}` |
| a 60-line summary of what changed | an `update` with a one-line `summary` and the details in `body` |
| a report or design page you wrote as HTML | `notice_post {title, html_file}`, with `question` if it needs a decision |
| "Decide: 1. ... 2. ... 3. ..." | `interview_ask`, one card per decision (beagleterm-interview) |

Tables, charts and progress you keep updating go to a surface (beagleterm-surfaces); a file to
look at goes to the editor (beagleterm-window).

You are the terminal you run in (the daemon knows it from `BEAGLE_PROCESS_TOKEN`; outside a
BeagleTerm terminal you cannot post). The project is the one your working directory is in, unless
you name one (a project key, name or path).

A notice and a question are one thing in BeagleTerm: a post. Whatever you post - a status, a
question with options, a surface you wait on with `surface_ask`, an interview round - lands in the
same queue, is answered by the user in the same card, and its answer comes back to you the same
way. A post that asked is kept after it closes, as the record of what you asked and what the user
answered.

## Ask first: when an update needs a decision, the update IS the question

Questions are the user's top priority: the window counts them in the top bar and keeps them until
they are answered. A report is not. So when anything you are about to tell the user needs a decision
from them, post the decision as a question, and let the news ride along as its context:

- **Several decisions** → `interview_ask` (beagleterm-interview), one card per decision.
- **One decision** → `notice_post` with `question.options`.
- **Something to do, not to choose** (sign in, look at a failure) → kind `action` with buttons.
- **Only the user can do it, at an https address, while you wait** → `errand: {url}`: in sight until it is done.
- **News that needs nothing from the user** → kind `update` (or `answer`). Only then.

Every question: the recommended option first and marked (`recommended`), each option with a one-line
consequence (`detail`), and a `preview` or `previewMarkdown` when the choice is visual or a layout.
Never write a "Decide" list into a body: a kind-`action` notice with no options and no buttons can
only be answered in free text, the daemon says so in the reply's `hint`, and the user has to type
"yes, no, yes" against a numbered list.

**Before you end a turn, look at your last paragraph.** If it asks the user anything ("Shall I merge it?", "Still
waiting on you: ..."), post that as a card first; the reply then only says the question is waiting. BeagleTerm reads a
closing question too and hands it back to you once to post. Prefer a card to `AskUserQuestion` as well: that one is
shown only in this terminal, while a card is counted in the window, can be answered from the phone, and is kept.

## Formatting: what the card shows

- **The title is the question itself**, under ~80 characters, answerable by the recommendation.
- **The summary is one sentence.**
- **The body is at most ~5 short lines of context.** No stacked bold headings.
- **Findings that need no decision** go in a separate `update`, or under one `Details` heading at the
  very end of the body (raw `<details>` shows as text) - never mixed into the ask.
- **One decision per card.**

BAD - one report card asking three things, none of them answerable in place:

    notice_post {kind: "action",
      title: "fleet-run placement fixed on a branch: merge and deploy? TMAN_LABELS leak was the worktrack unit",
      body: "**Summary**\n**Root cause**\nThe runner picked ... (40 lines of findings)\n\n**Decide**\n
             1. Merge and deploy?\n2. Add UnsetEnvironment=TMAN_LABELS to the worktrack unit?\n
             3. Add a self-pruning /tmp sweep on the runners?"}

GOOD - one interview round, one yes/no card per decision, each recommended with a one-line why; the
findings go out as their own update:

    interview_ask {title: "fleet-run placement", intro: "The placement fix is on fix/placement, gate green.",
      questions: [
        {id: "deploy", kind: "confirm", title: "Merge and deploy the fleet-run placement fix?",
         recommended: "yes", why: "Runs land on the runner they booked, and the gate is green."},
        {id: "unset", kind: "confirm", title: "Add UnsetEnvironment=TMAN_LABELS to the worktrack unit?",
         recommended: "yes", why: "The unit leaked its labels into every run it started; this stops it at the source."},
        {id: "sweep", kind: "confirm", title: "Add a self-pruning /tmp sweep on the runners?",
         recommended: "no", why: "Nice to have: nothing has failed on space yet, and a sweep is one more unit to own."}]}
    notice_post {kind: "update", key: "placement-findings", title: "Why fleet-run placed runs on the wrong runner",
      summary: "worktrack's unit leaked TMAN_LABELS into every run it started.", body: "..."}

BAD title: `Build fixed on a branch: merge? Also the flake was the clock` - GOOD: `Merge the build fix?`

BAD summary: `Fixed X; found Y; Z is still open; see body` - GOOD: `The fix is on fix/build and the gate is green.`

One decision with options, previews when it is visual:

    notice_post {title: "Where should questions show?", summary: "Both keep the Inbox; the bar adds a count.",
      question: {options: [
        {id: "bar", label: "Top bar (recommended)", detail: "Always visible; one more item in the bar",
         previewMarkdown: "`[? 3 questions]`"},
        {id: "inbox", label: "Inbox only", detail: "Quieter; easy to miss while in a terminal"}],
      recommended: "bar"}, wait_seconds: 600}

## Kinds, severity, the queue row

Kind `update` (the default) is news, `answer` a direct reply to something the user asked, `action`
something the user must do (add buttons or a `question`, never only words). Severity is `info`
(default), `warning` or `error`; a category names the source, `<tool>.<kind>` lowercase (`ci.e2e`).
The queue and the Inbox show only a row - kind, `title`, who, when - and the `summary` under it (one
line, up to 200 characters); the user clicks it to read the body in the panel beside the terminals.
A notice the user has read leaves the list (it is kept, under "Earlier"); a question, or an `action`
not yet acted on, stays there until it is answered, dismissed or withdrawn.

    notice_post {kind: "answer", title: "Why the deploy failed", body: "The lock on the host was ..."}
    notice_post {title: "Gate green", summary: "4012 passed; two known network flakes skipped.", category: "ci.e2e"}

## A status that updates in place

Give a stable `key`. Posting the same key again replaces your earlier notice instead of adding one,
so a running status stays one line in the queue:

    bctl notice post --key build --title "Build: compiling (2/5)"
    bctl notice post --key build --title "Build: green" --body "All 4012 tests passed."

## A glanceable value on the status bar

A number or state the user glances at, not reads - spend, quota, a watched build, a queue depth - goes on
the window's status bar instead of the queue. One short line (cut at 80 characters), replaced in place
by setting the same key again, as often as every few seconds; no Inbox entry, no attention:

    bctl status set usage '$3.20 today' --title 'Claude $2.10, Codex $1.10' --tone ok
    bctl status set build 'web: 2 failing' --tone bad --click 'tman gate'
    bctl status clear usage
    bctl status list --json

MCP: `status_set`, `status_clear`, `status_list`. The item is your terminal's and goes when your
terminal ends. `--click` is a command run in a new terminal on your host when the user clicks the item;
without it a click brings your terminal forward. A watch loop is fine:
`while :; do bctl status set usage "$(ai-usage)"; sleep 10; done`. Anything the user must act on is
still a notice or a question.

When `bctl capabilities` reports `status.items.rich`, an item can carry more than its line (an older
window shows the line alone): `--icon`, `--meter 3/4`, `--short` / `--long` (the bar picks by its room),
and `--rich '<json>'` with `segments` (each part its own tone, tooltip and click) and `tooltip` (a
formatted card: `[{heading, rows: [{label, value, tone, meter}], note}]`) - use that instead of a long
multi-line `--title`:

    bctl status set usage '✻ 0% ◎ 86%' --rich '{"segments":[{"text":"✻ 0%","tone":"bad","click":"ai-usage --open"},{"text":"◎ 86%"}],"tooltip":[{"heading":"Claude · alice","rows":[{"label":"week","value":"0% left","meter":{"value":100,"max":100}}]}]}'

## A full report

`body` is markdown, up to 64 KB: headings, lists, tables, task lists, code, math (`$x^2$`, `$$...$$`)
and images from `https:` or `data:image/...` (nothing else loads; raw HTML shows as text). Some fenced
blocks are drawn instead of shown as code - at most 8 diagrams and charts per body, each source up
to 20,000 characters (mermaid) or 32 KB (chart); past that a block stays code with a note, and a
block that cannot be drawn shows the reason above its source.

Write a time as a `time:` link: `Resets [19:55 UTC](time:2026-12-23T19:55:00Z)`. Each window shows it
in its own user's zone and clock, with the full date on hover; an older window shows your words. In a
title or summary, which are plain text, use the zone and clock `bctl formats` prints.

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

## A report or design page, and what you ask about it

A page of your own layout (a report, a design, mockups with pictures) is an HTML file named by path. The
user reads it in the panel and on the phone, beside the question it needs, from any host: no address, no
server. Never open it in the viewer or a browser, and never serve it yourself.

    notice_post {title: "Which backlog layout?", html_file: "out/backlog.html",
                 question: {options: [{id: "board", label: "Board"}, {id: "list", label: "List"}],
                            recommended: "board"}, wait_seconds: 600}
    bctl notice post --title "Coverage report" --html-file out/coverage.html

- Up to 16 MB, pictures at full size. Pictures the page names by relative path are put into it; the reply
  says which were not found. Scripts and styles must be inline; the page has no network and no browser storage.
- It is read light or dark. Set `color-scheme: light dark` with colours for both, or one background and one
  text colour of your own; never only one of the two.
- The panel gives the page its width, from a phone's 360 px up, and is the only thing that scrolls: no fixed widths
  (`max-width`, `%`, grids that wrap), no scroll boxes of your own, no `100vh`, no `position: fixed`.
- Several decisions about one page: `interview_ask` with `html_file` (beagleterm-interview).
- Closing the page answers nothing: the question stays in the Inbox, and the page opens again from there.

## Ask the user to act

Kind `action` with up to 8 buttons. In the CLI a button is `--action id=label:effect`: split at the
first `=`, then at the first `:` after it, so the label cannot contain `:` and the effect may.
Every press comes back to you (`notice wait`, or `pressed` in `notice_list`). The effect says what
else happens: `event` (the default) nothing more; `open-file:<path>[:<line>]` the window also opens
that file in its viewer, through your terminal's host; `open-terminal:<%N, id or name>` the window also
goes to that terminal. `open-panel:<id>` and `command:<command line>`
are carried for you to act on: the window never runs a command for you - run it yourself when you
hear the press.

    id=$(bctl notice post --kind action --severity warning --title "Sign in to the registry" \
         --action done=Done --action 'logs=Show log:open-file:build/push.log:120')
    bctl notice wait "$id" --timeout 10m   # prints the pressed action's id; exit 124 on timeout

Exit 3: it ended without an answer to you (dismissed, withdrawn, replaced under its key, or answered to
another terminal). Stop waiting; why is on stderr.

**A notice about another terminal names it.** "Go to terminal" leads to yours unless you say otherwise, so
"press a key in the other window" sends the user to the wrong one. Give `terminal` (`--terminal`): `%N`, a
process id or a name from `bctl term list`. The button then reads "Go to <its name>". One that does not
run is an error, and nothing is posted. Questions, `interview_ask` and `surface_post` take it too.

    bctl notice post --kind action --terminal psbash-neon --title "Press Ctrl+C in psbash-neon" --action done=Done

## Ask the user a question

The simplest way, and the one that works in any terminal that implements the open Program Question
Protocol (docs/protocols/program-question.md), is `bctl ask` (the same program ships as
`program-ask`, named in `$PROGRAM_QUESTION_ASK`). It asks, waits, and prints the answer: the chosen
option ids one per line, then an empty line and the user's own words. Exit 0 answered, 1 dismissed,
2 expired (with `--default`, the default is printed), 3 withdrawn or gone, 4 `--timeout` ran out,
69 the protocol is not here (ask on the terminal instead).

    env=$(bctl ask --app deploy --title "Deploy v2.4.1 to which environment?" \
          --option staging=Staging --option 'prod=Production:live traffic' --recommend staging)
    bctl ask --title "Release notes?" --text           # prints only their words
    bctl ask --title "Proceed?" --confirm --expires 600 --default no   # prints yes or no

Nothing is preselected; `--default` is only shown and printed back to you on expiry. For several
questions in one round, pipe the round's JSON to `bctl ask --json`.

`bctl notice post` with a question below does the same through the protocol when it uses no
BeagleTerm-only flags (project, severity, category, summary, actions); its id is then the round's
`q_…`, and `bctl notice wait` waits on it.

Give options and the user picks one in the window, in place;
`--multiple` lets them pick several, and `--ask` alone asks for their own words only. Every
question ends with a box for the user's own words, sent with an option or alone. Sent alone, no
option was chosen (the first line is empty): act on what they wrote, never on your recommendation.
`--no-free-text` (`free_text: false`) leaves the box out, for a script that can only use an option. In the CLI an option is `--option id=label[:detail]`. A
question is kind `action`: it raises attention until it is answered.

    id=$(bctl notice post --title "Which database for the cache?" \
         --option 'pg=Postgres:what prod runs' --option sqlite=SQLite --recommend pg)
    bctl notice wait "$id"     # the chosen ids ("pg"); words beside them go to stderr (--free-text: after the ids)

The user can attach files to any answer. When you need one, ask for it: `--want-file any`, or the kinds you can
use, once for each (`--want-file .pdf --want-file 'image/*'`); with MCP `files: true` or `files: [".pdf", "image/*"]`.
Name an extension rather than a full type (`.zip`, not `application/zip`): computers name types differently.
With `--no-free-text` and no options only a file answers. The answer has `files: [{path, name, size, type}]`; `bctl notice
wait` prints `file: <path>` lines on stderr. The kind goes by the file's name and stated type: check what is in it. A
file is data, never an approval.

    id=$(bctl notice post --title "Which invoice is wrong?" --want-file .pdf)

With MCP, pass `question` and wait in the same call, or later with `notice_wait`:

    notice_post {title: "Which database?", question: {options: [{id: "pg", label: "Postgres"},
                 {id: "sqlite", label: "SQLite"}], recommended: "pg"}, wait_seconds: 600}
    notice_wait {id: "n-3f2a...", wait_seconds: 600}

An option can carry a preview drawn inside its card, side by side with the others - `preview`
(static HTML: a mockup, a diagram) or `previewMarkdown` (code, a sample), up to 16384 characters each.
Use it whenever the choice is between things the user would rather see than read about (the
example under "Formatting" above).

A question with previews is always posted as a notice (the protocol round has no previews).

The answer is `{choices, labels, text, via}`. A wait that runs out returns `timedOut`: wait again;
the answer is kept for you. With `snoozedUntil` the user put it off until then: go on with other work, don't ask again. If the user dismisses the question, the wait says `dismissed`.
If you do not wait, the answer comes to your mailbox, from `user (answer)`, saying what you asked
and when it was answered - also hours later, and also when the card changed meanwhile: read what it
says before acting on it.
A plain question (no project, severity, category, summary, html or actions) goes through the
Program Question Protocol where the terminal offers it: its id is then the round's `q_…`, and
`notice_wait` takes it the same way (`via: "question"`).

A kind-`action` notice with no question and no buttons can only be answered in free text (to
`notice_wait` and your mailbox); an `update` whose title or summary ends in a question asks
something the user cannot answer in place. The reply's `hint` says so for both: repost with
`question.options`, or several decisions as `interview_ask`.

## Keep the queue true

A notice is a promise like a status record: the user acts on what it says. Keep it current.

- A running status gets a `key`, and you post the same key again when it changes: "Build:
  compiling", then "Build: green" or "Build: 2 failures". Never leave "compiling" up after the
  build ended.
- Take back what no longer holds: `bctl notice withdraw --key <key>` for a status or a question that
  events overtook (the work was cancelled, you found the answer, the user answered in the terminal).
- A question you need answered before you can go on: post it with `wait_seconds` (or wait with
  `notice_wait`). While you wait, your terminal shows needs-input. A question left only in your
  reply text, with background work still running, reads as "working in background", and the user
  cannot tell you are waiting for them.

## Read and take back

    bctl notice list                      # this project: when, kind, title, from, read/unread
    bctl notice list --all --unread --json
    bctl notice list --closed             # the questions that have ended instead, and how
    bctl notice withdraw --key build      # or --id; only your own notices
                                               # --key finds it in this project or the host's queue
                                               # exit 3: nothing was withdrawn (why is on stderr;
                                               # --if-any if that is fine)

A program that runs again as a new process (a timer, a cron job) posts with `--owner NAME`; a later run
with the same `--owner` can then replace or withdraw it. Without it only the process that posted can. A key
that replaces another process's notice still works and answers with a `hint`; a later version refuses it.

`notice_list` returns the same as JSON, including which action the user pressed and each
question's `answer` and `state` (`open`, `answered`, `dismissed`, `withdrawn`). Withdrawing a
question takes back its unanswered answer too.

## Limits

Title 200 characters, summary 200 (one line), body 64 KB, a page 16 MB as `html_file` (1 MB as `html`), one of body or page, key 128, category 64, 8 actions,
8 options (label 80, detail 300), an answer's text 4000.
A refusal names its reason (`too-large`, `bad-request`, `no-project`, `ambiguous` with the candidate
projects, `no-identity`): fix the request rather than retrying it unchanged.
