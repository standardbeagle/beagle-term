---
title: Agents in BeagleTerm
description: What a coding agent with BeagleTerm's plugin can put in front of you besides scrollback, where each appears, and how to answer.
---

In an ordinary terminal, a coding agent drops questions, tables, plans, and `localhost` URLs into one wall of scrollback, with a question buried paragraphs up. In BeagleTerm, the `beagleterm` [agent plugin](../coding-agents/#the-agent-plugin) gives it skills and an MCP server (the program an agent starts to get BeagleTerm's tools) so it puts buttons, tabs, approval cards, and web pages in front of you instead.

Claude Code 2.1.280 or later loads it automatically in a terminal or `/claude` chat (a chat panel `/claude` opens), with no setup. With Claude Code installed and signed in, start `claude` in a terminal and ask:

```text
Ask me as a question whether to run the unit tests or the full suite first, with two options.
```

BeagleTerm opens the **question panel** beside your terminals (or above them in a narrow window) without taking focus. Its card lists options with the recommended one already selected, plus a box for your own words. Pick an option or type a reply, then click **Answer**; clicking an option alone doesn't send it. Closing the panel sends nothing and leaves the question open.

The plugin's skills usually guide the agent to pick the right control, though the agent may still print. You can ask by name—"ask me as a question", "show that as a table", or "open it in the BeagleTerm browser". [Setup for other agents](#setup-for-other-agents) is below.

## What you see

### Questions, interviews, plans, and notices

Anything the agent waits for—a question, interview, plan, form, or page needing input—opens in the question panel, not as a tab. Single-question options can each include a one-line note.

For several decisions, the agent opens an **interview** with one card each: choices, yes/no, sliders, rankings, mockups, or a sketch pad. Each card has a note box and **You decide** (interviews only) to hand that choice back. Click **Accept all recommendations** to take the defaults, then confirm the summary.

A plugin plan opens with **Approve** and **Request changes** (a `/claude` chat uses its own plan buttons).

A **notice** shows a title and one-line summary. Open it in the question panel from the **Inbox** (beta) sidebar list, or with `Ctrl+Alt+J` when it needs you. Ordinary updates stay quiet, while one asking for action lights up its **desktop** tab—a sidebar tab with its console, terminals, and chats. The tab doesn't light while that desktop is in front in a focused window. Unfocused windows get an OS notification (sound is off by default). The **status bar** counts waiting items, and `Ctrl+Alt+J` jumps to the next one.

![Three questions buried in a long report become question cards to click](film:asks-with-buttons)

### Tables, charts, and pinned notes

Display-only output—a table, chart, list, progress bar, or HTML page—opens as a **surface**, a tab in front of the agent's terminal in the same **pane** (tile). The terminal stays on the tab next to it; to see both side by side, click **Move ▾** on the tab and pick **New pane right**.

For status that shouldn't scroll away, it can place a **pinned note** (one line above output) or a **live widget** (a block above the terminal). All three update in place and survive closing the window because the **session server** (the background program holding your work) owns them, though a server restart clears them.

![A claim about a faster search is measured in a live chart beside the terminal](film:show-me)

### Web pages and dev servers

Starting a dev server opens nothing by itself. When the agent opens a URL, BeagleTerm checks **Settings > General > Browser > Open web pages in**: your **System browser** (default) or the **BeagleTerm browser**, a panel beside your terminal. Ask for the BeagleTerm browser by name to show the app it's building there, or run `bctl browser open` to open a panel either way.

On WSL or SSH hosts, BeagleTerm forwards `localhost` automatically so you don't need a tunnel. Sign-in pages always open in your system browser.

![A page is built, tried and fixed in a browser panel beside the terminal](film:app-in-a-panel)

### Files, diffs, and build checks

Opening a file shows an **editor overlay** over your terminals at the line the agent named. Text the agent writes there stays unsaved until you save it. The agent's direct edits on disk aren't held for review. When the agent has a diff, it posts a card where you can open the diff.

A build or test run started through BeagleTerm keeps going if the agent ends or the window closes. For recognized builds, tests, and linters, a **Checks** chip appears on the terminal's block. Click it to open the **Checks** panel of failed tests and `file:line` errors; it never opens on its own.

### Working with multiple agents

Messages between agents wait in the receiver's **mailbox** with an unread envelope count on that terminal, instead of pasting into its prompt. When the receiver is idle, BeagleTerm types `[beagleterm] 1 unread message from ...` so that agent checks its mail. Disable that with `BEAGLE_MAILBOX_PING=off`.

Helpers from Claude Code's agent teams and panes from `tmux split-window` open as ordinary terminals beside the agent, so you can watch, type in, or close them.

### Secrets

When a command needs an API key from **Settings > Secrets**, BeagleTerm puts it in that command's environment without showing the agent. A command the agent writes can still use or print it, though BeagleTerm redacts known values from output the agent reads through BeagleTerm.

## Answering

Click **Dismiss** to cancel a request and notify the agent. An answered panel closes itself two minutes later unless the agent asked to keep it open. Waiting items and answered questions also live in the **Inbox** (beta).

Buttons on a card or surface do nothing until clicked. When one offers a command, the card shows `Type into the terminal (you press Enter):` and a **Type it** button, which types it without pressing Enter. That applies only to buttons; the agent still runs its own commands under its own permissions.

By default you can answer plugin questions and notices from a phone paired over Tailscale. Permission prompts for `/acp` and `/claude` chats follow separate rules; see [Coding agents](../coding-agents/).

![A question card is answered with the web page in view beside the chat](film:answer-beside-the-page)

## When an agent still prints

Agents keep working notes in the terminal. If a notice ends in a question with no options, the session server tells the agent to post a question card instead. A question printed only in scrollback isn't caught, so tell the agent "post that as a question".

## Setup for other agents

Codex, opencode, Copilot CLI, Qwen Code, and goose have BeagleTerm's tools when you start them in a BeagleTerm terminal. For Gemini CLI, Crush, Factory Droid, and Cursor CLI, a card asks once before BeagleTerm adds them. See [what each agent gets](../../agents/plugin/#other-agents-in-a-terminal).

To add the skills too, or to use them outside BeagleTerm, run:

```bash
bctl agents setup --agent codex
```

Replace `codex` with another agent's name, or `all`.

For `/acp` chats (Agent Client Protocol agents), the session server offers the MCP server with no setup. Tools that need a terminal, like surfaces, return `no-identity` there; notices, questions, and messages work.

To turn the plugin off or remove setup, see [the agent plugin](../coding-agents/#the-agent-plugin).

## If nothing shows up

If an agent stays in scrollback even when you ask for a question card:

- Run `claude --version` to confirm 2.1.280 or later. Older Claude Code doesn't load the plugin by itself. The marketplace commands or `bctl plugin install` ([the agent plugin](../coding-agents/#the-agent-plugin)) are how to install it.
- Run `bctl agents status` for other CLIs.
- Check **Settings > Add-ons** and Claude Code's settings to make sure the plugin is enabled. `BEAGLE_AGENT_PLUGIN` must not be set to `off`.
