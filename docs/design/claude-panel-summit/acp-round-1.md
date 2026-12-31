# /acp, round 1

**Result: 5.2 out of 10. The target is 9, with no attribute under 8.** The panel is not ready to replace the terminal.
All four judges voted. Questions in one form, interrupting, waiting messages and a long chat that survives a reload are as
good as in the terminal or better. Approvals are the weakest attribute: edits are approved unseen, and when two
subagents ask at the same time, one of the two approvals is lost.

This is the first score of the `/acp` chat, so there is nothing to compare it with. `/claude` got 3.9 in its first round
and [6.1 in its second](round-2.md), on the same commit as this one.

Scored on 30 December 2026 with the [scoring sheet](scoring-sheet.md), unchanged. It was written for `/claude`; the judges were
told to read it as the `/acp` panel against `agy` in a terminal.

| | |
|---|---|
| BeagleTerm | `d5309a195` (main when the scored runs started) |
| Agent | Antigravity CLI (`agy`) 1.6.6 on both sides |
| Model | Gemini 4 Neon, high, on both sides |
| Settings | no personal settings, rules or MCP servers. Both sides in agy's default mode: the terminal then asks before commands only, the panel at "Ask" also before edits |
| Screen | 1440 x 900, dark, headless browser |

## Votes

| Judge | Completeness (x2) | Speed (x2) | Clarity (x1.5) | Trust in approvals (x1.5) | Recovery (x1) | Keyboard and accessibility (x1) | Accuracy (x1) | Weighted |
|---|---|---|---|---|---|---|---|---|
| astra | 6 | 6 | 5.5 | 4.5 | 5 | 5.5 | 6 | 5.6 |
| neon | 4.5 | 5 | 4.5 | 3.5 | 4.5 | 4.5 | 4.5 | 4.5 |
| fable | 5 | 5.5 | 5.5 | 4 | 5 | 5.5 | 5 | 5.1 |
| glm (text only) | 5 | 5.5 | 6 | 4.5 | 5 | 5 | 6 | 5.3 |
| **Median** | **5** | **5.5** | **5.5** | **4.25** | **5** | **5.25** | **5.5** | **5.2** |

Missing votes: none. glm got the text evidence without the pictures, as planned. neon is the same model that worked on
both sides, which could bias it. It gave the lowest score of the four.

## Problems, worst first

Ordered by the harm they do and how many judges named them. "Work" names the Worktrack task: E is what you approve
and what the agent did, F is sessions, sign-in and the keyboard (see below).

| # | Problem | Tasks | Named by | Work |
|---|---|---|---|---|
| 1 | Two approvals at once: the second takes the place of the first, which can't be answered any more. Its row says "running", and it fails after a minute | 7 | all four | E |
| 2 | An edit is approved without seeing the change; the card shows only the file name | 1, 2 | all four | E |
| 3 | A finished turn shows names of files and commands, but no change, no output and not that a test run had failed | 1 | astra, neon, fable | E |
| 4 | An earlier conversation can't be picked up: `/resume` goes to the model as a message, a chat opened again is empty | 6 | all four | F |
| 5 | Subagents are two rows "Run invoke_subagent", without name, task or state; an approval does not say who asks | 7 | all four | E |
| 6 | A plan has no approve, reject or comment. The text names `/artifact`, which only the terminal has, the row shows a long path of dots, and the mode still says Plan while agy builds | 2 | all four | E |
| 7 | With an expired sign-in the header says "Connected" and "Ready", and the message blames a missing model. No next step | 9 | all four | F |
| 8 | After each answer the keyboard falls to the page, and a new or reloaded chat starts outside the message box | 1-4, 6-8 | all four | F |
| 9 | In a long chat PageUp in the message box and Ctrl+F do nothing | 8 | all four | F |
| 10 | Escape at rest leaves the chat for the console | 8 | astra, neon, fable | F |
| 11 | No "always allow", so the same command is asked for again and again; Deny takes no reason | 1, 2 | all four | E |
| 12 | A pasted picture is asked for again: a Read approval, and a long storage path in the user's own message | 4 | all four | F |
| 13 | After a reload the messages carry the time of the reload, and the clock starts at 0 s | 8 | astra, neon | F |
| 14 | "Edited 1 file" and "Ran 1 command" stand there while the approval is still open | 1, 2 | neon | E |
| 15 | Answered questions and the chosen answers can't be seen afterwards | 3 | neon | E |
| 16 | The question form is taller than its place: "Answer" is out of sight until one scrolls. The three "Other" fields have no name for a screen reader | 3 | astra, neon | F |
| 17 | The header cuts project, branch and folder to a few letters in every picture | all | us | F |
| 18 | Commands the agent does not have here (`/resume`, `/login`) are sent to the model without a word | 6, 9 | astra, neon, fable | F |

Checked in the code and by asking agy directly over the protocol (ACP) the panel uses:

- **1:** the chat has one place for an open request (`pendingPermission`), and a new request overwrites it. It
  happened in both runs of task 7.
- **2 and 3:** agy sends the change with the approval, and the change, the output and the exit code with the finished work.
  The panel gets them and does not show them.
- **4 and 12:** agy announces a list of sessions, loading one, and pictures in a message. BeagleTerm uses neither the list
  nor the pictures.
- **11:** here agy offers less than in its terminal: only "Allow" and "Deny", each for one time. "Always allow"
  needs a rule of BeagleTerm's own.

What the panel does better than the terminal, by the judges' own words: all questions on one screen, waiting messages
with buttons to edit, remove or send them, and readable plans and long chats. All 52 messages were still there after a reload.

## Rejected

| Claim | Why |
|---|---|
| fable: "You stopped after 9s" is wrong for the second interrupted answer | It is right: that answer began at 27.5 s and was stopped at 36.1 s. The "20s" in the header counts the whole chat |
| fable: a waiting message should be held after interrupt-and-send | It was sent after the answer, as a waiting message should be, and has a Remove button |
| fable: the panel should show every choice the agent sends with an approval | It does. agy sends only two. The missing "always allow" stays accepted as 11 |
| fable: `/resume` hung on "Thinking..." | The script stopped it after three seconds. That it goes to the model is true (4) |
| fable, neon: the button for a turn's work is named "turn-fold-toggle" | That is a mark for tests. The accessibility tree names it by its text |
| fable: the send button has only an arrow as its name | Its name is "Send the message" |
| fable, neon: a card that appears should take the keyboard | Left out on purpose, as for `/claude`: a key meant for something else must never approve |

## Not possible on either side

Not scored as a fault of the panel:

- **A used-up limit (task 9).** agy gets that far only with a real sign-in, and that is never sent to a stand-in server.
- **`/login` (task 9).** agy does not know this command in the terminal either.
- **Search in a conversation (task 8).** agy's terminal has none of its own; a terminal window can search its text.

## The work

No open task covered the `/acp` panel, so there are two new, large ones under `01masyrpe4y1ajc3j2r4rdgv4z`. Much of the shell is
shared with `/claude`; both tasks say which `/claude` task to read first.

| | Task | Problems |
|---|---|---|
| E | `01mb5028qwwtanb43s5a5dd291`: approvals, plans and work you can judge | 1, 2, 3, 5, 6, 11, 14, 15 |
| F | `01mb502984y680b2w3xts1dh83`: sessions, sign-in and the keyboard | 4, 7, 8, 9, 10, 12, 13, 16, 17, 18 |

E matters most, and problem 1 comes first in it: it breaks work that the user has approved.

## Limits of this round

- **Task 9 is mocked.** Real agy with a made-up sign-in, talking to a stand-in on loopback that refuses it. The error texts are
  agy's own, but need not be those of a sign-in that was good once.
- **Task 6:** yesterday's session is a real one, held minutes before. The panel's had only the first of its two questions, because
  the second needs an approval that agy can't ask for without a screen.
- **Task 4, terminal:** the machine had no clipboard for agy. The picture was dropped on the terminal, which pastes its path.
- **Task 8, terminal:** the script's terminal has no window that scrolls, so the terminal's own scrolling was not shown.
- Each task was judged from one run per side, by a script, and the parts ran on more than one machine. Its times show steps and
  waiting, not how fast a person is.
- The judges got shortened logs and still pictures, not the recordings.
- Some tasks were run again because the driver was wrong and not the panel: 2 on both sides (it followed Claude's way of
  approving a plan) and 7 in the panel (it noted that the finished turn showed nothing of its tools, which was
  untrue). The runs they replace were not judged.

## Evidence

Not in the repository. In `~/.cache/agent-work/claude-summit/acp-1/` on the machine that started the runs:

| Folder | Holds |
|---|---|
| `as2-p136`, `as5-p2`, `as1-p` | panel, tasks 1, 3 and 6; 2; 4, 5 and 9 |
| `as5-p7`, `as4-p8` | panel, tasks 7; 8 |
| `as1-t`, `as4-t2`, `as4-t8` | terminal, tasks 1, 3 to 7 and 9; 2; 8 |
| `judge`, `votes` | what the judges read, and what they answered |
