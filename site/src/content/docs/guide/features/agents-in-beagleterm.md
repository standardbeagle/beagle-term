---
title: Agents in BeagleTerm
description: What a coding agent running in a BeagleTerm terminal can show you besides text, and what each looks like on your side.
---

After this page you know what an agent in a BeagleTerm terminal can put in front of you, where it shows up, and how to answer it.

A coding agent (Claude Code, Codex, Gemini CLI and others) running in a BeagleTerm terminal gets the `beagleterm` [agent plugin](../coding-agents/#the-agent-plugin): skills and an MCP server that let it use the window instead of printing everything into its terminal. You do not have to be watching that terminal. What it posts reaches you on any desktop, in the Inbox and on your phone.

The plugin steers the agent to the right one of these without being told. You can also ask for one by name: "ask me as a question", "show the results as a table", "open it in the browser panel".

## What you see

| The agent wants to... | What it uses | What you see |
| --- | --- | --- |
| ask you one decision | a notice with question options | An option card in the project's queue and the Inbox, with the agent's recommended option marked and a one-line consequence on each. Click an option; the answer goes straight back to the agent. The top bar counts open questions. |
| ask several things, or settle a plan first | an interview | An item in the panel that lists everything waiting for you, one card per decision: choices, yes/no, sliders, rankings, side-by-side mockups, a sketch pad. You can accept every recommendation at once. The agent ends with a summary you confirm or correct. |
| tell you it finished, is blocked, or needs you | a notice | A row in the project's queue with a one-line summary. Click it to read the full report beside your terminals. "Needs you" notices raise attention: the desktop's tab lights and you get a system notification if you are elsewhere. |
| show results, a plan, a table or a chart | a surface | A panel above the agent's output: a table, a chart, a progress bar, a form or a full HTML page. It updates in place as the agent works. A pinned note keeps one status line visible. A plan to approve has Approve and Request changes buttons. |
| show you a web page or dev server | the browser | The page opens in your own browser or in a browser panel beside the terminal, as your "Open web pages in" setting says. On a WSL or SSH host, `localhost` is forwarded for you. Sign-in pages always open in your system browser. |
| show you a file or a diff | the editor and viewer | The file opens in an editor overlay at the right line, or an offer on the agent's terminal opens a diff. When the agent replaces the text of an open editor, the change stays unsaved so you see it first. |
| run a long build or test suite | operations and checks | The run keeps going if the agent or the window closes. Its results, with failed tests and `file:line` diagnostics, appear in the Checks panel. |
| ask another agent something | the mailbox | Nothing is typed into the other agent's prompt. The message waits in its mailbox, and an envelope with the unread count marks that terminal in every view until the agent reads it. |
| use an API key | secrets | The agent runs the command with the key you stored in Settings > Secrets. It never sees the value and never asks you to paste one. |
| start helpers | panes | Each helper opens as a tile beside the agent's terminal (agent teams and other tmux tools work as is). You can watch it, answer it and stop it. |

## Answering

- **Questions and interviews** are answered in place, in the window or on your phone. Leaving a question open is "not now", never an answer. The agent keeps waiting.
- **Your own words count.** Every question has a note box, and choices have "something else". "You decide" hands the decision back to the agent.
- **Nothing runs by itself.** A surface's buttons act only when you press them. A command an agent offers is typed into its terminal only after you agree, and never with Enter pressed for you.

## When an agent still prints

Agents keep their working notes in the terminal. If one asks a question in plain text anyway, the session server tells it, in the reply to its post, to ask it as a question with options. You can always say "post that as a question".
