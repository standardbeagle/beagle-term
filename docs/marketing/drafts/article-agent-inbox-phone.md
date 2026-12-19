---
title: "One inbox for every coding agent, on your desk and on your phone"
description: "How BeagleTerm collects every agent's questions and permission prompts into one Inbox, and how the optional phone web host answers them over your tailnet, with nothing exposed to the internet."
target_keyword: "claude code on phone"
secondary_keywords: ["manage multiple coding agents", "claude code notifications when it needs input"]
venue: "dev.standardbeagle.com blog (canonical) + dev.to; LinkedIn article version for the agency audience"
status: DRAFT, not published
---

# One inbox for every coding agent, on your desk and on your phone

Run three or four coding agents at once and most of your time goes to checking on them. One is waiting for permission to run its tests. One finished ten minutes ago. One asked a question in plain text that scrolled away. You only find out by cycling through terminals.

BeagleTerm, a desktop terminal for running agents, routes all of that to one place. This post shows what an agent can ask for, where it shows up, and how the optional phone client answers it.

## Four agents, one set of states

Every long-running terminal in BeagleTerm reports the same five states: disconnected, needs input, stalled, working, or ready. Claude Code started through `/claude`, an ACP agent such as GitHub Copilot CLI, Antigravity or opencode started through `/acp`, and a bare `claude`, `codex` or `gemini` typed at a shell prompt all use the same set. For a bare CLI, BeagleTerm finds it among the shell's child processes and tells working from idle by how recently it wrote. Claude, Codex and Gemini also show needs-input when an approval prompt is on screen.

States are ordered by what they ask of you. Disconnected outranks everything, and needs-input outranks working. A turn is still technically open while a permission prompt is up, and showing that as "working" is how a prompt ends up waiting behind a spinner for an hour.

"Stalled" is measured from the agent's last output, not from when the turn started, so a slow agent that is still writing does not get flagged.

## Questions as cards, not scrollback

An agent in a BeagleTerm terminal gets the `beagleterm` plugin: skills plus an MCP server. Claude Code loads it on its own inside a BeagleTerm terminal. `beaglectl agents setup` registers it with Codex, opencode, Gemini and Copilot. With it, an agent can:

- Ask one decision as an option card, with its recommended option marked and a one-line consequence on each choice.
- Ask several things at once as an interview: choices, yes/no, sliders, rankings, side-by-side mockups.
- Post a notice that it finished, is blocked, or needs you.
- Put a plan in front of you with Approve and Request changes buttons.

These land in the project's queue and in the Inbox. A "needs you" notice lights the desktop's tab, and you get a system notification if you are looking at something else. Leaving a question open counts as "not now". The agent keeps waiting and never takes silence as an answer.

If an agent asks a question in plain text anyway, the session server's reply to that post tells it to ask with options.

## Answer once, cleared everywhere

You might have the desktop window, a second window, and a phone open at the same time. When you answer a question in one of them, the others have to stop asking at once. A question answered on the phone that still flashes on the desktop teaches you to ignore the flash.

So nothing decides on its own that an item is settled. Each kind of item has one owner in the session server: posts, consent prompts, terminal activity. Every client sends your act to that owner and shows the state the owner broadcasts. The first answer wins, a repeated answer changes nothing, and each item records where it was settled: on the desktop or on the web client.

## The phone client

The phone client is an add-on. A web host called `beagle-web` ships beside the app in the installer and the portable zip. It does nothing until you start it, and the desktop app never needs it.

It is reachable only from your Tailscale tailnet. Setup takes five steps in **Settings → Remote access**:

1. Check that Tailscale is connected.
2. Press **Start the web host**.
3. Press **Publish on my tailnet**, which runs `tailscale serve --bg --https=8443`.
4. Press **Show a pairing code** and scan the QR code with the phone. The code works once, for a few minutes.
5. Allow the device on the computer when it asks.

A paired phone shows what needs you first, across every terminal. An agent's permission menu becomes buttons. You can answer posted questions, swipe away what is done, browse terminals by project, and open any terminal to read it.

By default a phone can answer agent questions, watch terminals, and type into agents' terminals. It cannot read files or change settings. Three more permissions are off until you turn them on for that device: typing into plain shells, starting `claude` or `agy` in a project, and approving "allow another client" prompts, which asks for Face ID or a fingerprint every time. **Revoke** cuts a device off at once.

## How this compares with Claude Code Remote Control

Anthropic shipped [Remote Control](https://www.techradar.com/pro/anthropic-reveals-remote-control-a-mobile-version-of-claude-code-to-keep-you-productive-on-the-move) for Claude Code in February 2026. You start a session on your computer and continue it in the Claude mobile app or on claude.ai. It needs a paid Claude plan and supports one remote session per Claude Code instance. If you run a single Claude Code session and use the Claude app anyway, Remote Control is the simpler choice.

BeagleTerm's Inbox covers a different case: several agents, possibly from different vendors, on several hosts (Windows, WSL distros, SSH boxes), with their questions in one list. It runs on your own machines and your own tailnet. There is no BeagleTerm account or BeagleTerm cloud service involved.

## Limits

- The phone client needs Tailscale on both the computer and the phone.
- The desktop client is Windows 11 x64 or Linux x64. macOS is an untested preview.
- An agent without the plugin can't post questions or notices. BeagleTerm still shows its state from outside: working or idle for the CLIs it recognises, plus needs-input for Claude, Codex and Gemini.

The code is Apache-2.0 at github.com/standardbeagle/beagle-term.
