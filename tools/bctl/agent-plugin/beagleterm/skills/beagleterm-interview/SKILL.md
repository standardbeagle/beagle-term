---
name: beagleterm-interview
description: Ask the user several questions at once in a page beside your BeagleTerm terminal - one card per decision with your recommendation on each, shown as option cards, side-by-side mockups, sliders, rankings, buckets, a statechart or chart to check, or a sketch - with the answers coming straight back to you from any WSL/SSH host, then a summary they confirm or correct, with the interview_ask, interview_summary and interview_done MCP tools or bctl interview. Use when you have open questions before you start, when "here's the plan" or a report needs the user to decide two or more things, when asking whether to do A, B or C, before writing a plan or spec, when choosing between designs or UI variants, or when the user says grill me, interview me or ask me questions - instead of a numbered list of questions in your reply.
---

# Interview the user

A page beside your terminal holds the conversation: you post a round of questions, the user answers
in the page, and the answers come back to the call that is waiting for them. Each round updates the
same page, and the decision log (every earlier question and answer) stays on it. It works the same
from a WSL or SSH host as locally, because the page travels through BeagleTerm, not a server you run.

## Instead of printing

Before: a reply ending "A few questions: 1. Postgres or SQLite? 2. Keep 7 days of logs? 3. Anything
it must never store?" - the user types "pg, yes, secrets" and you parse it.

After: `interview_ask` with three cards (`choice` with the recommended option marked, `scale`
recommended 7, `text`); each answer comes back typed, with any note the user added. One decision
alone is a `notice_post` question (beagleterm-notices); a document to approve is `surface_ask`
(beagleterm-surfaces).

## How to ask well

- **Facts are yours, decisions are theirs.** Read the code, the docs and `git log` first. Never ask
  what you can look up; ask what only the user can decide (intent, trade-offs, taste, priorities).
- **Start small, then follow the hint.** Open with 3-5 questions, the ones that unblock the most.
  Every result carries `nextRoundHint`, how many questions the user can take next at the pace they
  just answered; ask about that many next (never more than 12). A question that depends on an
  earlier answer waits for a later round. A `statechart`, `tree`, `chart` or `sketch` question is
  worth three ordinary ones: put at most one or two in a round, and count each as three against the
  hint.
- **Say what is optional.** Every question is required unless it has `required: false`. The user sees
  "Optional" on it and can send without it; it comes back in `leftEmpty`, which is settled: do not ask
  it again. End with `{title: "Anything else?", kind: "text"}` if you want: it is optional by itself.
- **Skipped means later, not no.** The user can send what they have answered; the rest come back in
  `skipped`. Ask them again in a later round (or decide them yourself if they stop mattering), and
  do not read a skip as an answer.
- **Recommend every time.** Give `recommended` and `confidence`, and phrase the title so accepting
  the recommendation answers it ("Keep the log in SQLite?"). The user can take all of them at once.
- **Say what each choice costs** in `body` or an option's `detail`, and why the decision matters in
  `why`. Two to four options is usually right.
- **Their own words are an answer, not a fallback.** Every question has a note box, choices have
  "something else", and every round ends with a field of its own, returned as `note` beside
  `answers`. Read those first, they are where the real requirements show up; that last one can come
  alone, with every question `skipped`. "You decide"
  means exactly that: choose, and say what you chose.
- **Show it when seeing beats reading.** For layouts, UI variants or diagrams, give each option a
  `preview` (static HTML) and they appear side by side. Code or a sample goes in `previewMarkdown`.
  Requirements and trade-offs stay as text.
- **End on a summary.** When the frontier is empty, `interview_summary` lists what you understood,
  one editable line each, tagged with where it came from (`file:docs/x.md`, `git:`, `answer`,
  `guess`). Act only on `confirmed`. Then `interview_done` with what you are doing next.

## A report or design to read first

Give the page with the round: `html_file` (`--html-file`) is a path to an HTML file, up to 16 MB with its
pictures. The user reads it beside the questions, on the phone too, and it stays through later rounds until
you pass another. Do not post the page separately, open it in a browser or serve it.

## An update that needs decisions is a round

When the news you are about to post needs the user to decide two or more things, do not write them
into a notice body as a "Decide" list - ask them as one round, one card per decision, and post the
findings separately as a plain update (beagleterm-notices has the worked example). A yes/no decision
is a `confirm` card: the title is the question (under ~80 characters), `recommended` is the answer
you would give, and `why` is one line on what it buys or costs.

## The tools

    interview_ask {title: "Event log", intro: "Three decisions before I write the migration.",
      questions: [
        {id: "store", title: "Keep the log in SQLite?", why: "Decides how old events are queried",
         confidence: "high", options: [{id: "sqlite", label: "SQLite", detail: "indexed, one file", recommended: true},
                                       {id: "jsonl", label: "JSONL", detail: "greppable, no queries"}]},
        {id: "days", title: "Keep 7 days?", kind: "scale", min: 1, max: 30, recommended: 7,
         labels: {min: "a day", max: "a month"}},
        {id: "never", title: "Anything it must never hold?", kind: "text"}]}

It waits up to 600 seconds and returns `status` with `answers` (each with its `label`, `note`,
`delegated` or `acceptedRecommendation`, `skipped` or `leftEmpty`, and `seconds` spent on it), `text`, one decision
line per question, `skipped` (the ids to ask again), `leftEmpty` (optional, left without an answer), `seconds` (the total) and
`nextRoundHint`. Statuses:

| status | what to do |
|---|---|
| `answered` | Ask the next round, or summarise when nothing is left |
| `ended` | The user has heard enough: decide the rest yourself, then `interview_done` |
| `revisit` | Ask `question` again in the next round, starting from `previous` |
| `timeout` | The round is still up; call `interview_ask` with no questions to keep waiting |
| `taken` | Another wait already has the answer: read it with `bctl surface archived <archiveId>` |
| `dismissed` | The user closed the page; carry on in the terminal |

Kinds: `choice` (one), `multi` (several), `text`, `confirm` (yes/no), `scale` (a slider: `min`,
`max`, `step`, `labels`), `rank` (order the options; the user drags them by the handle on the left of each row, and may add items you
did not list: they come back as `added` labels and in `order` as `added-N`), `pickorder` (choose
`min` to `max` of the options, then order only those: `order` is the chosen ids; `recommended` is a
list), `buckets` (sort the options into 2-6 named columns, given as labels or `{id, label}` in
`buckets`; the user may add items; the answer is `buckets: {columnId: [ids]}` with `labels` and any
`unplaced`; recommend with each option's `bucket` or a `{columnId: [ids]}` map — good for
must/should/won't, now/later/never). An option is a label or
`{id, label, detail?, recommended?, bucket?, preview?, previewMarkdown?}`.

Four kinds ask the user to react to something you drew rather than pick from a list:

- `statechart` — **check a lifecycle or flow you inferred.** `states` (labels or
  `{id, label, detail?, initial?, final?}`, at most 16) and `arrows` (`{from, to, label?, breaks?,
  mayBreak?}`, at most 20; `breaks: "the lock"` marks a transition you think breaks something). The
  user confirms it or corrects it: rename or remove a state or arrow, add a missing arrow, or flag one
  as wrong with a note. Answer: `confirmed` and `corrections` (`{op: rename|remove|wrong|add, target,
  id, to?, note?, from?, label?, what}` — `what` is the correction in words). No `recommended`.
- `tree` — **a decision with follow-ups.** `tree: {title, body?, recommended?, branches: [{id, label,
  detail?, outcome?, next?: <node>}]}`, at most 40 nodes and 6 deep; each answer reveals the next
  node, and the branch you mark `recommended` is labelled at each one. `recommended` on the question
  is the whole path (`["yes", "time"]`). Answer: `path` (branch ids), `steps` (each node's title and
  the label taken), `complete`, and the leaf's `outcome`.
- `chart` — **"does this data look right?"** `chart: {type: bar|line, categories, series: [{id?,
  label, values}], unit?, xLabel?, yLabel?}` (6 series, 40 categories). The user clicks points or
  shift-clicks a range and tags it `wrong`, `why` or `note`, and gives a verdict. Answer: `verdict`
  (`right` / `off`) and `annotations` (`{series, seriesLabel, from, to?, at, tag, note?}`, `at` the
  category names). No `recommended`.
- `sketch` — **"show me".** A canvas (pen, three colours, eraser, clear) and, unless `voice: false`,
  a voice recording; without a microphone the user types instead. The drawing and recording are
  saved on the host running bctl (`interviews/<id>/` in its state directory — `bctl paths` — newest 200 kept) and the
  recording is transcribed there — never by a third-party service. Answer: `sketch` (a PNG path),
  `audio` (a path), `transcript` when one could be made, otherwise `transcription: "unavailable"` and
  a `transcriptionNote` saying where the audio is, and `text` for anything typed. Read the PNG with
  your image tool. Ask for a sketch when a layout or a picture in their head is the question.

Transcription uses `BEAGLE_TRANSCRIBE` (a command line; `off` disables it), else whisper.cpp
(`BEAGLE_WHISPER_MODEL`) or `whisper-ctranslate2` / `whisper` on the PATH.

In the BeagleTerm window the questions are drawn natively (its theme, touch, drag to rank); other
clients show the same round as a page. Both answer identically, so write for neither.

Each round you wait on is a post in one thread (beagleterm-notices): the user can find an open
round in the project's queue and the Inbox, and every answered round, and the summary they
confirmed, stays there as the record. Answers reach you the same way however they were given.

While a round waits, your terminal reads as needs-input ("Waiting for your answer: <title>"): the
desktop's tab lights and the user gets a notification if they are looking elsewhere. In the window
the interview is an item in the one panel that lists everything waiting for the user: the panel opens
for it by itself but never takes the keyboard, and the marker on your terminal (or /claude chat, or
its dock card) and the Inbox open it there, with earlier rounds listed under it. Closing the panel is "not now", never an answer: the round keeps waiting with what they typed.
`dismissed` comes only from an explicit Dismiss.

    interview_summary {items: [{text: "Events go to SQLite, kept 7 days", provenance: "answer"},
                               {text: "Secrets are never logged", provenance: "answer"},
                               {text: "Nothing reads events older than a day today", provenance: "guess"}]}
    -> {status: "confirmed", edits?} or {status: "revise", edits: [{id, from, to}], note}

Confirmed with edits means "right, as corrected": take the edits as given. Revise means something is
still wrong: ask about it in another round.

    interview_done {message: "Writing the migration now."}

Use one `id` per conversation (the default is `interview`); a second interview at the same time
needs its own id.

## From a shell, or an agent without MCP

    bctl interview ask --title "Event log" --questions - < round1.json   # prints the answers as JSON
    bctl interview wait                                                  # after a timeout (exit 124)
    bctl interview summary --summary - < summary.json
    bctl interview done "Writing the migration now."

Exit 0 when the user answered, 2 when they dismissed it, 124 on a timeout.
