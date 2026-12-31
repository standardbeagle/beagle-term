# /claude, round 2

**Result: 6.1 out of 10, up from 3.9. The target is 9, with no attribute under 8.** The panel is not ready to replace
the terminal. All four judges voted. Questions, following subagents, interrupting and waiting messages are now as good
as in the terminal or better. Approvals are still the weakest attribute: the user approves edits and plans without
seeing them.

Scored on 30 December 2026 with the [scoring sheet](scoring-sheet.md), unchanged since before round 1.

| | |
|---|---|
| BeagleTerm | `d5309a195` (main when the scored runs started) |
| Claude Code | 2.1.358 on both sides, as in round 1 |
| Model | Haiku 5.5, as in round 1. In plan mode the panel answered with Sonnet 5.6, and now says so |
| Settings | no personal settings, plugins or MCP servers; both sides ask before edits; Claude's automatic notes off in task 6 |
| Screen | 1440 x 900, dark, headless browser |

## Votes

| Judge | Completeness (x2) | Speed (x2) | Clarity (x1.5) | Trust in approvals (x1.5) | Recovery (x1) | Keyboard and accessibility (x1) | Accuracy (x1) | Weighted |
|---|---|---|---|---|---|---|---|---|
| astra | 6.5 | 7 | 7 | 4 | 5.5 | 6 | 6.5 | 6.2 |
| neon | 5.5 | 6 | 6 | 3.5 | 4.5 | 4.5 | 5.5 | 5.2 |
| fable | 6 | 7 | 7 | 4.5 | 5 | 5.5 | 6.5 | 6.0 |
| glm (text only) | 6 | 7 | 6.5 | 4.5 | 6.5 | 6.5 | 7 | 6.3 |
| **Median** | **6** | **7** | **6.75** | **4.25** | **5.25** | **5.75** | **6.5** | **6.1** |

Missing votes: none. glm got the text evidence without the pictures, as planned.

## Change since round 1

| Attribute | Round 1 | Round 2 | Change | Mostly because |
|---|---|---|---|---|
| Completeness | 3.75 | 6 | +2.25 | tool history, questions with options, pasted pictures, a list of older conversations |
| Speed | 5 | 7 | +2 | one form for several questions, no detour to resume |
| Clarity | 3.5 | 6.75 | +3.25 | the answer grows on screen; edits, commands and subagents stay readable afterwards |
| Trust in approvals | 2.75 | 4.25 | +1.5 | no work on approvals has reached main yet; what stands around the card is easier to follow |
| Recovery | 3.25 | 5.25 | +2 | `/resume` works, an interrupted answer is marked |
| Keyboard and accessibility | 5 | 5.75 | +0.75 | the question form has names and roles; focus is as before |
| Accuracy | 4.5 | 6.5 | +2 | state, model change and interrupted turns are said |
| **Weighted** | **3.9** | **6.1** | **+2.2** | |

The last column is our reading, not the judges'. Every judge scored higher than in round 1, by 1.6 (fable) to 3.0 (glm).

## Problems, worst first

Ordered by how many judges named them and the weight of the attributes they hurt. "Work" names the Worktrack task:
B is approvals, C is sessions, D is writing and the keyboard (see below). "R1" gives the number in round 1.

| # | Problem | Tasks | Named by | R1 | Work |
|---|---|---|---|---|---|
| 1 | An edit is approved without seeing the change; the card shows only the path | 1, 2 | all four | 1 | B |
| 2 | A plan is approved without seeing it; a changed plan is not shown either, the old text stays in the chat | 2 | all four | 2 | B |
| 3 | An expired sign-in has no next step: `/login` is refused, the header says "Ready", nothing points to "Open in terminal" | 9 | all four | 8 | C |
| 4 | Denying takes no reason, so changing a plan costs a denial, a whole turn and a new message | 2 | all four | 9 | B |
| 5 | After each answer the keyboard falls to the page, and a new, resumed or reloaded chat starts outside the message box | 1-4, 6, 8 | all four | 14 | B, D |
| 6 | In a long chat PageUp in the message box and Ctrl+F do nothing | 8 | all four | 12 | C |
| 7 | A used-up limit shows its end, but offers no way to go on by itself then | 9 | all four | 17 | C |
| 8 | After a reload all of the user's own messages are gone, and so is the number of turns | 8 | astra, neon, fable | 11 | C |
| 9 | What "Always allow" allows is only in the button's tooltip | 1, 2, 4 | astra, neon, fable | 13 | B |
| 10 | Approving a plan offers no choice of what follows; an edit has no "accept edits for this session". Three more approvals | 2 | neon, fable, glm | new | B |
| 11 | A picture the user pasted is asked for again: a Read approval, and a long storage path in the user's own message | 4 | astra, neon, fable | new | D |
| 12 | Escape at rest leaves the chat for the console | 8 | astra, neon, fable | 15 | C |
| 13 | A resumed conversation shows all its old messages with the present time | 6 | astra, neon | new | C |
| 14 | A denial by the user is shown in red as "failed after 1s" | 2 | astra, fable | new | B |
| 15 | Resuming from an empty chat leaves the empty one beside the resumed one, as "#2"; the turns count from 1 again | 6 | neon | new | C |
| 16 | The list of conversations has no preview and no rename | 6 | neon | new | C |
| 17 | The header cuts project, branch and folder to a few letters in every picture | all | neon | 21 | D |
| 18 | "This turn failed." is small, pale grey text | 9 | neon | new | D |
| 19 | Untrue or unclear numbers: 0 tokens after an interrupted answer, "ctx 0" after a refusal, arrows for tokens the other way round in the header and under a message | 1, 5, 9 | neon, fable | 18 | D |
| 20 | In plan mode the list says Haiku while the status line says Sonnet. A line in the chat explains it | 2 | astra | new | D |
| 21 | An answered question shows only the first question afterwards; the answers are folded away | 3 | neon | new | B |
| 22 | No view of all changed files next to the chat, as the terminal has | 1, 2 | fable | new | B |
| 23 | The terminal asks whether to trust the folder; the panel starts Claude there without a word | all | glm | new | B |

Gone since round 1: no text while Claude writes, no trace of a turn's work, subagents not shown, several questions in
one text box, a pasted picture that vanishes, an older conversation that can't be found, an interrupted answer without
a mark, a question's text field without a name. Not shown this time, so not known: prices typeset as maths (19 in round 1)
and whether an approval says that a subagent asks (20).

What the panel does better than the terminal, by the judges' own words: a form with all questions at once, live progress
of each subagent, and a waiting message with buttons to edit, remove or send it.

## Rejected

| Claim | Why |
|---|---|
| glm: numbered lists show without their numbers | They have them in every picture. The text evidence leaves list numbers out, and glm got no pictures |
| glm: after choosing an option the focus is on an unnamed input | The evidence line has no name because it reads only labels set on the element itself. The accessibility tree of the same moment names every choice |
| all four: a card that appears should take the keyboard | Left out on purpose, as in round 1: a key meant for something else must never approve. Task B gives the card a shown shortcut instead |
| fable: only the first approval was possible from the keyboard | The script clicked the later ones by its own choice. That the focus is lost after each answer is true (5) |

## The work

No new task: every accepted problem belongs to one of the three open tasks, and is noted there.

| | Task | Problems |
|---|---|---|
| B | `01matxyq97krkynk0r2843qh83`: approvals and plans you can judge | 1, 2, 4, 5, 9, 10, 14, 21, 22, 23 |
| C | `01matxyqpk2xqpbx28gfftd1vy`: sessions that survive and can be found | 3, 6, 7, 8, 12, 13, 15, 16 |
| D | `01matxyr45gsfwhpyjnz0y6dwr`: writing and the keyboard | 5, 11, 17, 18, 19, 20 |

B matters most: it holds the two worst problems and the lowest attribute, which counts one and a half times.

## Limits of this round

- **Task 9 is mocked.** Real Claude Code, but its server was a stand-in on loopback that answered with an expired
  sign-in and then a used-up limit, using a made-up token and an empty configuration. No real sign-in was touched.
  Pull request #1657, not on main at the scored commit, makes a signed-out chat say so in its header again.
- **Task 6:** yesterday's session is a real one, held minutes before and dated back 26 hours.
- **Task 4, terminal:** the machine had no clipboard for Claude Code. The picture was dropped on the terminal, which
  pastes its path.
- **Task 2, terminal:** the script took the first choice, which also turns auto mode on. That is why the terminal asked
  less afterwards.
- **Task 5, terminal:** Claude thought for more than a minute before its first word. The judges were told that this is
  the model.
- **Task 8, terminal:** the script's search in the transcript found nothing, so the terminal's search was not shown.
- Each task was done once per side, by a script, and parts ran on two machines. Its times show steps and waiting, not
  how fast a person is.
- The judges got shortened logs and still pictures, not the recordings.
- Three tasks were run a second time, because the driver was wrong and not the panel: 4 (it made a detour that is no
  longer needed), 6 (it looked for the conversation in another home folder than Claude) and 7 in the terminal (it took
  an answer for a prompt). The faulty runs were not judged.

## Evidence

Not in the repository. In `~/.cache/agent-work/claude-summit/round-2/` on the machine that started the runs:

| Folder | Holds |
|---|---|
| `cs2-p1`, `cs2-p2`, `cs2-p8` | panel, tasks 1 to 3; 5, 7 and 9; 8 |
| `cs2-p46` | panel, tasks 4 and 6 |
| `cs2-t1`, `cs2-t7`, `cs2-t8` | terminal, tasks 1 to 6 and 9; 7; 8 |
| `judge`, `votes` | what the judges read, and what they answered |
