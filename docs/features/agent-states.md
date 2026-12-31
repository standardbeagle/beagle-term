# What each agent shows

What BeagleTerm shows for an agent CLI in a terminal, with nothing set up: **working**, **needs you** (a permission, a question,
a sign-in), **done** and **failed**. The agents are the entries of `AgentCatalog`; adding one there is the only edit in the daemon,
and its colour and mark go in `dock-identity.ts`.

Where a state comes from:

- **report**: the agent says it itself, over [OSC 7501](program-status.md).
- **screen**: BeagleTerm reads it off the screen (`ActivityClassifier`).
- **notification**: a desktop notification or the bell of an agent that does not report. It always means needs you
  ([the rule](program-status.md#notifications-and-the-bell-of-an-agent-that-does-not-report)).
- **output**: only from how recently the agent wrote. Quiet reads as ready, a question on the screen included.
- **–**: not shown.

How it was found out:

- **tried**: the real program ran in a terminal on 31 December 2026, and what it wrote is replayed by `AgentRecordingTests`.
- **source**: read in the agent's source or its shipped JavaScript on 31 December 2026, and not tried.
- **program file**: found as text in a compiled program, with its release notes. Not tried, and the least certain.

| Agent | Version | Working | Needs you | Done | Failed | Found out |
|---|---|---|---|---|---|---|
| Claude Code (`claude`) | 2.1.358 | report | report: permission, question | report | report | tried. Sign-in not tried |
| Codex (`codex`) | 0.180.0 | report | report: permission, question, sign-in | report | report | tried: folder trust, working, failed. Command approval, question, sign-in and done: source (Codex was not signed in) |
| Antigravity (`agy`) | 1.6.7 | report | report: permission, sign-in | report | report | tried: permission, working, done. Sign-in and failed: release notes |
| opencode 1.x (`opencode`) | 1.19.6 | screen | screen: permission, question | ready, not told apart from done | – | tried. Sign-in not tried |
| opencode 2.x (`opencode`) | 2.7.0 | report | report: permission, question | ready; done only with an experimental setting | the same setting | source |
| Copilot CLI (`copilot`) | 1.0.129 | report | report: permission, question | report | report | source |
| Qwen Code (`qwen`) | 0.35.1 | report | report: permission, question | report | report | source |
| Goose (`goose`) | 1.64.0 | report | report: permission, question | report | report | source |
| Crush (`crush`) | 1.2.1 | report | report: permission, question, AWS sign-in | report | report | source |
| Kimi (`kimi`) | 2.12.0 | report | report: question, sign-in. Permission not found | report | report | source |
| Pi (`pi`) | 1.12.0 | report | report: permission, question, sign-in | report | report | source |
| Atomic (`atomic`) | 0.12.12 | report | report: permission, question, sign-in. Not its folder trust prompt | report | report | source |
| Kiro (`kiro-cli`) | 3.14.0 | report | report; kinds not found | report | report | source |
| Factory Droid (`droid`) | 1.44.1 | report | report; kinds not found | report | not found | program file |
| Amp (`amp`) | 0.0.1798747244 | report | report; kinds not found | not found | not found | program file |
| Gemini CLI (`gemini`) | 0.74.1 | screen | screen: permission. Its notifications too, once switched on | ready, not told apart from done | – | source |
| Cursor CLI (`cursor-agent`) | 2026.12.29 | output | – | output | – | source. It notifies only terminals it knows |
| Aider (`aider`) | 0.86.2 | output | – (its notifications, off by default, go to the system, not the terminal) | output | – | source |

Done shows as ready with the result's words; failed as ready with `Failed: …`.

## Agents that report only to terminals that understand it

No agent here decides by the terminal's name whether to report. Two ways were found:

- **It asks first** (`OSC 7501;?`), and reports when the terminal answers: Claude Code, Antigravity, Pi, Atomic, Kimi, and, as far
  as their program files show, Factory Droid and Amp. BeagleTerm answers that question, so there is nothing to tell them. Kimi
  does not ask inside tmux, screen or zellij.
- **It reports without asking**: Codex (not to a VTE terminal before 0.54), opencode 2.x, Copilot CLI, Qwen Code, Goose, Crush and
  Kiro.

BeagleTerm therefore sets no variable for them. It never says in `TERM_PROGRAM` that it is another terminal, and never edits an
agent's own settings. Pi, Atomic and Kimi have a variable that switches reports on without the question (`PI_PROGRAM_STATUS=1`,
`ATOMIC_PROGRAM_STATUS=1`), and Antigravity has `AGY_CLI_OSC7501=on`: they are for a multiplexer that swallows the question.

Desktop **notifications** are different: Cursor CLI, Codex, Kimi, Qwen Code, Gemini CLI and opencode do choose by the terminal's
name. For a name they do not know, Codex, Kimi and Qwen Code ring the bell, Gemini CLI sends `OSC 777`, and Cursor CLI sends nothing.

## An agent that shares its name

Unrelated programs are called `pi` and `atomic` too. One of them counts as the agent only when its process runs on Node or Bun, or
when its script lies in the agent's package (`AgentProcessDetector.Match`). Secrets are the exception: a command `pi` never gets the
secrets kept from agents, because a secret can't be taken back.

On Windows the process list has no command lines, so an agent that runs as `node.exe` is not named on its card. Its reports work the
same. macOS has no process list here.
