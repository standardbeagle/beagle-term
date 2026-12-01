---
name: beagleterm-interview
description: Interview the user in a page beside your BeagleTerm terminal - rounds of questions with your recommendation on each, shown as option cards, side-by-side mockups, sliders and rankings, with the answers coming straight back to you (no copy and paste, from any WSL/SSH host) - then a summary they confirm or correct, with the interview_ask, interview_summary and interview_done MCP tools or beaglectl interview. Use when a task has open decisions only the user can make, before writing a plan or spec, when choosing between designs or UI variants, or when the user says grill me, interview me or ask me questions.
---

# Interview the user

A page beside your terminal holds the conversation: you post a round of questions, the user answers
in the page, and the answers come back to the call that is waiting for them. Each round updates the
same page, and the decision log (every earlier question and answer) stays on it. It works the same
from a WSL or SSH host as locally, because the page travels through BeagleTerm, not a server you run.

## How to ask well

- **Facts are yours, decisions are theirs.** Read the code, the docs and `git log` first. Never ask
  what you can look up; ask what only the user can decide (intent, trade-offs, taste, priorities).
- **Start small, then follow the hint.** Open with 3-5 questions, the ones that unblock the most.
  Every result carries `nextRoundHint`, how many questions the user can take next at the pace they
  just answered; ask about that many next (never more than 12). A question that depends on an
  earlier answer waits for a later round.
- **Skipped means later, not no.** The user can send what they have answered; the rest come back in
  `skipped`. Ask them again in a later round (or decide them yourself if they stop mattering), and
  do not read a skip as an answer.
- **Recommend every time.** Give `recommended` and `confidence`, and phrase the title so accepting
  the recommendation answers it ("Keep the log in SQLite?"). The user can take all of them at once.
- **Say what each choice costs** in `body` or an option's `detail`, and why the decision matters in
  `why`. Two to four options is usually right.
- **Their own words are an answer, not a fallback.** Every question has a note box and choices have
  "something else"; read those first, they are where the real requirements show up. "You decide"
  means exactly that: choose, and say what you chose.
- **Show it when seeing beats reading.** For layouts, UI variants or diagrams, give each option a
  `preview` (static HTML) and they appear side by side. Code or a sample goes in `previewMarkdown`.
  Requirements and trade-offs stay as text.
- **End on a summary.** When the frontier is empty, `interview_summary` lists what you understood,
  one editable line each, tagged with where it came from (`file:docs/x.md`, `git:`, `answer`,
  `guess`). Act only on `confirmed`. Then `interview_done` with what you are doing next.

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
`delegated` or `acceptedRecommendation`, `skipped`, and `seconds` spent on it), `text`, one decision
line per question, `skipped` (the ids sent back unanswered), `seconds` (the round's total) and
`nextRoundHint`. Statuses:

| status | what to do |
|---|---|
| `answered` | Ask the next round, or summarise when nothing is left |
| `ended` | The user has heard enough: decide the rest yourself, then `interview_done` |
| `revisit` | Ask `question` again in the next round, starting from `previous` |
| `timeout` | The round is still up; call `interview_ask` with no questions to keep waiting |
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

In the BeagleTerm window the questions are drawn natively (its theme, touch, drag to rank); other
clients show the same round as a page. Both answer identically, so write for neither.

While a round waits, your terminal reads as needs-input ("Waiting for your answer: <title>"): the
desktop's tab lights and the user gets a notification if they are looking elsewhere. The page shows
above your terminal, or above the transcript when you run in a /claude chat panel.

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

    beaglectl interview ask --title "Event log" --questions - < round1.json   # prints the answers as JSON
    beaglectl interview wait                                                  # after a timeout (exit 124)
    beaglectl interview summary --summary - < summary.json
    beaglectl interview done "Writing the migration now."

Exit 0 when the user answered, 2 when they dismissed it, 124 on a timeout.
