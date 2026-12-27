# Round 1: the baseline

**Result: 3.9 out of 10. The target is 9, with no attribute under 8.** The panel does not replace the terminal yet.
All four judges voted. Trust in approvals is the weakest attribute: the user approves edits and plans without
seeing them.

Scored on 26 December 2026 with the [scoring sheet](scoring-sheet.md), which was committed before the first run and
has not changed since.

| | |
|---|---|
| BeagleTerm | `68868b76a` (main when the scored runs started) |
| Claude Code | 2.1.358 on both sides |
| Model | Haiku 5.5. In plan mode the panel's status line showed Sonnet; the panel did not ask for it |
| Settings | no personal settings, plugins or MCP servers; both sides ask before edits; Claude's automatic notes off in task 6 |
| Screen | 1440 x 900, dark, headless browser |

## Votes

| Judge | Completeness (x2) | Speed (x2) | Clarity (x1.5) | Trust in approvals (x1.5) | Recovery (x1) | Keyboard and accessibility (x1) | Accuracy (x1) | Weighted |
|---|---|---|---|---|---|---|---|---|
| astra | 4.5 | 5.5 | 4 | 3 | 3.5 | 5 | 5 | 4.4 |
| neon | 3.5 | 4 | 3 | 2.5 | 3 | 3.5 | 4 | 3.4 |
| fable | 4 | 5.5 | 4 | 3.5 | 4 | 5 | 5 | 4.4 |
| glm (text only) | 2.5 | 4.5 | 2.5 | 2 | 3 | 5 | 4 | 3.3 |
| **Median** | **3.75** | **5** | **3.5** | **2.75** | **3.25** | **5** | **4.5** | **3.9** |

Missing votes: none. glm got the text evidence without the pictures, as planned.

## Problems, worst first

Ordered by how many judges named them and the weight of the attributes they hurt. "Work" names the Worktrack task.

| # | Problem | Tasks | Named by | Work |
|---|---|---|---|---|
| 1 | An edit is approved without seeing the change; the card shows only the path | 1, 2 | all four | B |
| 2 | A plan is approved without seeing it; the card says only "ExitPlanMode" | 2 | all four | B |
| 3 | A finished turn keeps no trace of its work: no diffs, commands or output, only a count | 1, 2, 7 | all four | A |
| 4 | Yesterday's session can't be picked up: no list, `/resume` is refused, and `--resume <id>` is sent to Claude as a message | 6 | all four | C |
| 5 | Subagents are not shown: no names, assignments, progress or reports | 7 | all four | A |
| 6 | Several questions become one text box, without the options and their descriptions | 3 | all four | existing item 1 |
| 7 | A pasted picture vanishes without a word | 4 | all four | existing item 2, checked in D |
| 8 | An expired sign-in has no next step: `/login` is refused and the header says "Ready" | 9 | all four | C |
| 9 | Denying takes no reason, so changing a plan costs a denial, a whole turn and a new message | 1, 2 | astra, neon, fable, glm | B |
| 10 | No text while Claude writes: nine seconds of an empty chat, while the terminal shows the answer growing | 5 | astra, neon, glm | A |
| 11 | After a reload all of the user's own messages are gone, and so is the number of turns | 8 | astra, neon, fable | C |
| 12 | In a long chat PageUp in the message box and Ctrl+F do nothing | 8 | all four | C |
| 13 | What "Always allow" allows is only in the button's tooltip; an edit has no such choice | 1, 2 | astra, neon, fable | B |
| 14 | The keyboard falls to the page after each answer, and starts outside the message box | 1-4, 7, 8 | astra, neon, fable | B, D |
| 15 | Escape at rest leaves the chat for the PowerShell start screen | 5, 8 | astra, neon, fable | C |
| 16 | An interrupted answer has no mark; a message overtaken by Ctrl+Enter has none either | 5 | astra, neon, fable | A |
| 17 | A used-up limit shows its end time, but offers no way to go on by itself then | 9 | astra, neon, fable, glm | C |
| 18 | Untrue details: 0 tokens for an interrupted answer, "Using Bash" while an edit waits, model "unknown" or "<synthetic>" | 1, 5, 9 | astra, neon, fable | A |
| 19 | Prices are typeset as maths: "$55 order with FOLD10 drops to $49.50" loses its spaces and dollar signs | 2 | astra, neon, fable | A |
| 20 | An approval does not say that a subagent asks | 7 | astra, neon | A, B |
| 21 | Low contrast on the user's messages, and a header status cut to a few letters | all | neon, fable | D |
| 22 | The question's text field has no name of its own for a screen reader | 3 | neon, and the code | D |
| 23 | An earlier text of a turn disappears when the next one arrives | 1, 7 | neon, and the code | existing item 1 |

What the panel already does well in this evidence: the first approval works from the keyboard, interrupting and
redirecting work, a waiting message can be edited, removed or sent at once, "needs you" is shown in the window as
well as in the chat, and typing stays quick after 25 long turns.

## Rejected

| Claim | Why |
|---|---|
| fable: the pictures show that text does appear while Claude writes | They show finished or interrupted answers. The panel never asks Claude Code for partial text |
| neon: the approval card should take the keyboard when it appears | Left out on purpose: a key meant for something else must never approve. Task B gives the card a shortcut instead |
| fable: the send button is only called "➤" | Its name for assistive technology is "Send the message" |

## The work

Four tasks in Worktrack, under "/claude and /acp chats: complete enough to replace the terminal":

| | Task | For | Problems |
|---|---|---|---|
| A | `01matxypwbp9j2scvvtmpsrfq5`: see what the agent did and is doing | Opus | 3, 5, 10, 16, 18, 19, 20 |
| B | `01matxyq97krkynk0r2843qh83`: approvals and plans you can judge | Opus | 1, 2, 9, 13, 14, 20 |
| C | `01matxyqpk2xqpbx28gfftd1vy`: sessions that survive and can be found | Opus | 4, 8, 11, 12, 15, 17 |
| D | `01matxyr45gsfwhpyjnz0y6dwr`: writing and the keyboard | neon | 7 (check only), 14, 21, 22 |

Two existing items cover the rest, and the four tasks say so instead of repeating them:

1. `01masynkatk8gpr5ty8xx4befz` (questions with options, failed turns, lost text): 6 and 23.
2. `01mat7jpwmnzeenkv4fty35pyh` (pasting and attaching files): 7. Its part for the chats reached main after the scored
   commit, so round 2 should score task 4 higher.

Tasks A and D also carry points from the parent's own list that the nine tasks can't show: thinking, to-do list,
`@file`, prompt history, drafts and start options. Nobody scored those.

## Limits of this round

- **Task 9 is mocked.** Real Claude Code, but its server was a stand-in on loopback that answered with an expired
  sign-in and then a used-up limit, using a made-up token and an empty configuration. No real sign-in was touched.
- **Task 6:** yesterday's session is a real one, held minutes before and dated back 26 hours.
- **Task 4, terminal:** the machine had no display and so no clipboard for Claude Code. The picture was dropped on the
  terminal, which pastes its path; Claude Code attached it as `[Image #1]`.
- **Task 5, panel:** the second long answer ended just before the extra message was sent, so it did not have to wait.
  The judges got one picture of a waiting message from a trial run on `11934adcd`. The chat's code is the same there.
- Each task was done once per side, by a script. Its times show steps and waiting, not how fast a person is.
- The judges got shortened logs and still pictures, not the recordings.
- Earlier trial runs were thrown away because the terminal side had used other settings than the panel.

## Evidence

Recordings, screenshots and logs of all nine tasks on both sides, the judges' evidence and their raw answers are not
in the repository. They are in `~/.cache/agent-work/claude-summit/` on the machine that started the runs:

| Folder | Holds |
|---|---|
| `claude-summit-p1` | panel, tasks 1 to 3 |
| `claude-summit-p2` | panel, tasks 4, 7 and 9 |
| `claude-summit-p5` | panel, tasks 5 and 6 |
| `claude-summit-p8` | panel, task 8 |
| `claude-summit-t1` | terminal, tasks 1 to 4 |
| `claude-summit-t2` | terminal, tasks 5, 7 and 9 |
| `claude-summit-t6`, `claude-summit-t8` | terminal, tasks 6 and 8 |
| `judge`, `votes` | what the judges read, and what they answered |

`claude-summit-p2` and `claude-summit-t2` also hold first tries of tasks 5 and 6 that were replaced.

To run the next round: `scripts/claude-summit/README.md`.
