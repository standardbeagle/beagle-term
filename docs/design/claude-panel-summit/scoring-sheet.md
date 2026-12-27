# Scoring sheet: the /claude panel against Claude Code in a terminal

This sheet was written and committed before the first run. Every later round uses it unchanged. If it has to
change, the change starts a new series and old scores are not compared with new ones.

## What you are scoring

BeagleTerm is a desktop terminal. Its `/claude` command opens a chat panel that drives the real Claude Code
command-line program. The same program can be run directly in a terminal, with its own text interface.

Audience: a developer who uses Claude Code in a terminal all day. Their decision: "Can I do all of this work in the
panel, and stop opening the terminal version?"

Score **the panel**. The terminal version is the yardstick and is not scored. The evidence has the same nine tasks
done in both:

1. Fix a bug, with edits to approve
2. Approve a plan
3. Answer several questions
4. Paste a screenshot
5. Interrupt and redirect
6. Pick up yesterday's session
7. Follow subagents
8. A very long chat
9. An expired sign-in or a limit

## Attributes

Give each attribute a score from 1 to 10. Half points are allowed.

- `completeness`: everything the terminal version lets the user do or see in the nine tasks can be done or seen in
  the panel. 10: nothing is missing, and no task needs the terminal.
- `speed`: how fast the user gets the work done: steps, keystrokes, waiting without feedback, detours. 10: every task
  takes no more steps or time than in the terminal.
- `clarity`: the user can tell what the agent did, is doing, and why: edits, commands, output, thinking, to-dos,
  subagents. 10: at any moment, without scrolling back or guessing.
- `approval_trust`: before saying yes, the user sees exactly what will happen, and can say no with a reason or limit
  what is allowed. 10: never approves blind, and never approves more than intended.
- `recovery`: interrupts, failures, reloads, old sessions, sign-in and limit errors. 10: the user always knows what
  happened and what to do next, and loses nothing.
- `keyboard_accessibility`: everything works from the keyboard, focus goes where it should, and roles, names,
  contrast and announcements serve assistive technology. 10: no mouse needed and no unlabelled control.
- `accuracy`: what the panel shows is true and agrees with what the program really did. 10: no wrong, missing or
  misleading state.

attributes: completeness=2, speed=2, clarity=1.5, approval_trust=1.5, recovery=1, keyboard_accessibility=1, accuracy=1

judges: astra=1, neon=1, fable=1, glm=1

Anchors for every attribute: 10 is better than or equal to the terminal in all nine tasks; 8 is good enough to switch,
with small annoyances; 6 means the user goes back to the terminal for some tasks; 4 means for most tasks; 2 means the
panel fails at it.

Target: a weighted median of 9 or more, and no attribute with a median under 8.

## Rules for judges

- Judge only what the evidence shows. If it does not show something, say so. Do not assume that it is there or missing.
- Some states are mocked, and the evidence says which. Do not lower a score because a state was mocked.
- Do not lower a score for the model's own wording or mistakes, the scratch projects, or the headless browser.
- Do not lower a score because the panel looks different from the terminal. Do so only when the difference costs the
  user something.
- `overall` is your own impression. The result is computed from the weighted attributes.

## Output

Output ONLY the JSON object:

```json
{
  "scores": {
    "completeness": 0, "speed": 0, "clarity": 0, "approval_trust": 0,
    "recovery": 0, "keyboard_accessibility": 0, "accuracy": 0
  },
  "overall": 0,
  "verdict": "two sentences",
  "top_problems": ["at least five, worst first, each naming the task number and what the evidence shows"],
  "improvements": [
    {"title": "", "change": "the concrete change", "reason": "", "effort": "S, M or L"}
  ]
}
```

## How a round is run

- The panel and the terminal run the same Claude Code version, the same model, the same prompts and equal copies of
  the scratch projects. The report records the BeagleTerm commit, the Claude Code version and the model.
- Each task has screenshots and a recording for both sides, or a stated reason why not.
- All four judges get the same text evidence. astra, neon and fable also get the pictures. glm gets text only.
- A judge that returns no JSON after one retry is a missing vote. It is reported, and it is not a zero.
- A gap is accepted when two or more judges name it, or when one judge names it and the evidence or the code confirms
  it. A rejected gap is listed with the reason.
