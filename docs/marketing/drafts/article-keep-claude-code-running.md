---
title: "Keep Claude Code running after you close the terminal (Windows, WSL and SSH)"
description: "Two ways to keep a Claude Code session alive when the terminal window closes: tmux on the host, or a terminal whose sessions live in a server. Step by step for WSL and SSH, with the limits of each."
target_keyword: "keep claude code running after closing terminal"
secondary_keywords: ["run claude code remotely", "claude code wsl", "claude code over ssh", "tmux for claude code"]
venue: "dev.standardbeagle.com/beagle-term/use/keep-claude-code-running/ (canonical) + dev.to cross-post with canonical_url"
status: DRAFT, not published
---

# Keep Claude Code running after you close the terminal (Windows, WSL and SSH)

Claude Code runs as a child of your terminal. Close the window, let the SSH connection drop, or let Windows restart the terminal for an update, and the agent goes with it, partway through its task.

There are two ways to stop that. The first is tmux on the host, which works today on any Linux or macOS machine and costs nothing. The second is a terminal whose sessions live in a server process rather than in the window. This guide covers both, then walks through the second with BeagleTerm on a WSL distro and an SSH box.

## Option 1: tmux on the host

If Claude Code runs on Linux, in WSL or on a remote box, start it inside tmux:

```bash
tmux new -s agent      # start a named session
claude                 # run the agent inside it
# press Ctrl+b then d to detach; close the terminal if you like
tmux attach -t agent   # later, from any terminal on that host
```

The tmux server owns the session, so closing the terminal only detaches you. Over a flaky connection, many people pair this with mosh. If you already work this way, it may be all you need.

What tmux does not give you: native Windows sessions, a way to see which of several agents is waiting on a permission prompt without attaching to each, and a way to answer from somewhere else. That is what the second option adds.

## Option 2: a terminal whose sessions live in a server

BeagleTerm is a desktop terminal for Windows and Linux built on the tmux model. A session server owns every terminal and agent chat, and the window attaches to it. On a WSL distro or an SSH host, BeagleTerm uploads and starts its own server the first time you connect, so nothing needs to be installed there beforehand.

You need:

- Windows 11 x64 with BeagleTerm installed (the [install guide](https://dev.standardbeagle.com/beagle-term/guide/install/) has the installer and the portable zip). The installer is not Authenticode-signed yet, so SmartScreen warns the first time.
- A WSL distro or an SSH host running Linux x64.
- Claude Code installed on that host, since that is where it will run.

### 1. Open the host

In a BeagleTerm tab, type one of these:

```text
/wsl Ubuntu-24.04
/workspace dev@build-box
```

`/wsl` with no name opens the default distro. `/workspace` takes `user@host` and reads your `~/.ssh/config`, including `Include`, `ProxyJump` and `IdentityFile`. Host keys are checked against `~/.ssh/known_hosts` on first use, and a changed key is refused.

The first connect takes longer than later ones. BeagleTerm probes the host, then uploads a session server to `~/.beagle-term`: a small framework-dependent build if the host has a .NET 10 runtime, otherwise a self-contained one that needs nothing installed. When you update the app, the next connect sees a different build and redeploys.

Use `/wsl` and `/workspace`, not `/ssh`. `/ssh user@host` opens a plain SSH terminal with no session server, so it has no persistence.

### 2. Start the agent

You have two ways to run Claude Code here.

At the shell prompt, type `claude` as you normally would. BeagleTerm recognises it among the shell's child processes and shows its state on the tab and in the dock: working, idle, or needs-input when an approval prompt is on screen. `beaglectl hooks install claude` adds hooks that report those states directly, and it backs up your settings first.

Or type `/claude` followed by a prompt. That opens Claude Code in BeagleTerm's chat view, driven over its streaming JSON protocol, with its permission prompts shown in the chat.

Either way the CLI runs on the remote host, because that is where the session is. One thing to check: the session server's `PATH` is not your interactive shell's `PATH`. If you installed Claude Code only through a line in `~/.bashrc`, the server may not find it.

Inside a BeagleTerm terminal, Claude Code also loads the `beagleterm` agent plugin for that session, without writing any config. The plugin lets the agent ask you a decision as an option card, post "done" or "needs you" notices, show a table or a chart beside its terminal, and open its dev server in a browser panel with the remote `localhost` port forwarded.

### 3. Close the window

Close BeagleTerm, or end its process from Task Manager. The agent is still running on the host, because it never belonged to the window.

Open BeagleTerm again. The tab comes back with its current screen, painted from the server's copy of it rather than replayed from a log. If you only want one tab out of the way, press Ctrl+W: the tab moves to the Detached list in the sidebar, keeps running, and comes back whole when you reattach it.

### 4. Answer it when it needs you

When the agent stops for permission, its tab and dock card show needs-input. If you are on another desktop or another app, you get a system notification. If the agent used the plugin to ask a question, the question waits in the project's queue and in the Inbox with its recommended option marked. You click an option and the answer goes back to the agent.

If you set up the optional phone web host, the same questions appear on your phone over your Tailscale tailnet. Answering in one place clears the item everywhere else.

## Limits of option 2

What survives depends on what happened:

| Event | What happens to a running agent |
| --- | --- |
| You close the window, or the window crashes | Keeps running. Reopening repaints its screen. |
| The network drops, or your laptop sleeps (agent on a WSL or SSH host) | Keeps running on the host. The window reconnects. |
| The session server is upgraded on a Linux host | Keeps running: the old server hands its terminals to the new one. |
| The local session server on Windows restarts, for example for an app update (agent in a local Windows terminal) | Stops. The transcript is kept, and an agent chat reopens read-only with a Resume button. WSL and SSH sessions are not affected. |
| The host reboots | Stops, with the same transcript and Resume behaviour. |

Other limits:

- Remote hosts must be Linux x64. ARM64 hosts are detected but have no payload yet.
- Port forwarding covers SSH workspaces only, TCP only, and stops when the window closes.

Comparisons with tmux, Zellij and other terminals are in the guide's [compare section](https://dev.standardbeagle.com/beagle-term/guide/compare/overview/).
