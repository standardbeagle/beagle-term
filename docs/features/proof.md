# Finished work brings its proof

An agent that finishes a backlog item hands in what shows it: a video of the thing in use, a presentation, an executive report, and the facts
for a press release. The user looks at it, accepts it or sends it back with a comment. The session server of the host the agent runs on keeps
the files and decides what is missing.

## What is asked for

| Kind | File | Asked for, unless you change it |
|---|---|---|
| `video` | `.mp4` or `.webm`, 30 to 90 seconds, with captions | when something visible changed |
| `presentation` | one `.html` file, a few pages: before and after, figures, what is not proven | always |
| `report` | one `.html` page in plain words: what is better and for whom, evidence, risk, cost, what comes next | always |
| `press-release` | `.md`, the facts with their evidence; another model writes the text from them | for a new feature or a release |

The agent is told as it starts, in its first prompt, and is held to what it was told then: a setting changed meanwhile counts for the agents that
start after it. Where something is asked for only when it applies, a reason is enough. Where it is always asked for, a reason is shown to the
user, and the proof still counts as missing.

You choose it in three places, and the nearest one counts: for the computer and for a project under **Settings, Finished work**, and for a single
task under **Choose its proof** as you add it. From a terminal: `bctl proof settings`, `bctl proof set [--project KEY] video=never report=always`
and `bctl backlog add --proof video=never`. A program in a terminal can change what is asked for, which counts for the tasks that start
afterwards and never for its own. The limits, the rule for old videos, the models and the private names are yours alone: a terminal is refused, and is told
only how many names there are.

Nothing here holds up the backlog. An item whose proof is missing is as finished as any other: it keeps no slot and no file, and blocks no item.

## Handing in

```bash
bctl proof add bl_3f9a0c1d2e video demo.mp4 --shows "the new search finds a file in a second"
bctl proof add bl_3f9a0c1d2e report report.html --shows "what is better, and what it cost"
bctl proof skip bl_3f9a0c1d2e press-release --why "a repair, no new feature"
bctl proof list bl_3f9a0c1d2e
```

Agents have the same as MCP tools: `proof_add`, `proof_skip` and `proof_list`. A terminal hands in for the item it runs and for no
other; `bctl` outside a terminal of the host, which can prove no terminal, is taken for the user's own. The file is sent as bytes, so the server never reads a path that a program names. Pictures beside an `.html` file are put into it. The commit a
file was made at is on record with it.

## The way of a proof

*At work*, *finished, proof missing*, *handed in*, *accepted*, *sent back*. What the user sent back is shown to them again only once something new
has come and the agent is finished again. What an earlier agent brought stays there, and does not count for the next one. Something that comes
after the user accepted is theirs to look at again. The model is [proof-lifecycle](../states/proof-lifecycle.md).

Sent back, the comment goes to the item's agent: into its terminal while that is open, else into its conversation, which is opened again. When
neither can be done the user is told why, and the comment stays with the proof. An agent that is at work, or whose terminal was opened just now,
gets it as soon as it takes a line; until then it lies in its mailbox. Another agent that starts on the task reads it in its first prompt.

A yes or no is on what was on the screen. If something came since, the user is asked to look again.

A notice tells the user what a finished task brought, or what is missing and why. It is one notice for a task, and it goes once they
accepted the proof or sent it back. The phone lists it in its Inbox under "To review", with the proof in it.

## Texts that are written from it

Two texts are written by a model from what was handed in:

- **The press release** of a task, from the facts its agent handed in. It is written once the task is finished, and again when other facts come.
- **An executive summary** of a project, from the reports and records of the work finished in a time. You ask for it on the project's page, with
  the first and the last day. It covers up to 60 tasks, the newest.

One model writes, and another checks each claim against the facts. What it finds is mended once; what it still finds then is shown with the text.
Each claim names the fact it rests on, as `[F3]`, and the list of those facts, with the task and the commit they come from, stands below the text.
A claim that names none is pointed out without any model.

They are drafts. BeagleTerm sends and publishes none: a press release leaves the computer only when you take it somewhere. Only you have one
written again; a program in a terminal and a paired phone can't.

At the start Gemini 4 Neon writes, through `agy`, and an OpenAI model reviews, through `codex`, both as you are signed in on that host. You can name other models of
these two programs under **Settings, Finished work**. Claude gathers the facts as the agent and can't be chosen here. Where a program is
missing or gives no answer, the text is shown as *unwritten* or *unreviewed*, with the reason, and you can try again. When a
text is there and the same facts could not be written up again, it stays, with the reason.

Private things are taken out of the facts before a model reads them, and out of the text again. Both programs run in an empty folder. `agy` may only
read there; `codex` has no shell, no web and none of your MCP servers. The model is [proof-draft](../states/proof-draft.md).

## Private things

Values of stored secrets, the computer's name, the path of the home folder and every name listed as `private` are taken out of a text as it is
handed in, and the record says how many. That can't be done for a video or for a picture in a page. For those there is only what the agent is
told: the real product with made-up data, on a test machine or in a clean window, never the user's desktop, other terminals or private files.

## How much is kept

One task keeps up to 300 MB and one computer up to 20 GB. A file over a limit is refused, and the refusal says so, and no video is
deleted for a file that would not fit all the same. Videos of accepted work are deleted
only by the rule you set; what they showed stays on record. Reports and presentations are never deleted by themselves.

Settings, Finished work shows how much is in use. The settings are in `proof.kdl` in the server's data folder, a line for each:

```kdl
video "when-it-applies"          // always, when-it-applies or never; the same for the three others
presentation "always"
report "always"
press-release "when-it-applies"
project "video=never,report=always git:example.com/app"   // what one project wants otherwise; once for each project
private "Example Client"         // taken out of every text; once for each name
task-mb "300"
host-gb "20"
writer "agy:gemini-4-neon-high"  // agy:MODEL or codex:MODEL
reviewer "codex:gpt-6.3-astra"
old-videos "keep"                // keep, when-full (the oldest go when room is needed), or a number of days
```

The files are in `proof/<item>/` beside it, with `proof.json` as the record, and the written texts in `proof/texts/`. The record outlives the backlog item.
