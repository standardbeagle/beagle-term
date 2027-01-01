---
title: BeagleTerm use cases
description: "Find the BeagleTerm setup for your problem: keep Claude Code running after you close the window, run it over SSH or in WSL, or answer it from your phone."
head:
  - tag: title
    content: BeagleTerm use cases - coding agents, SSH, WSL and phone
---

BeagleTerm is a desktop terminal for Windows and Linux that runs your shells, builds, and coding agents in a separate **session server** instead of inside the window. Closing the window leaves that work running unless you choose **Close all** in the top-left `≡` menu, though a computer restart still ends every running process. [Limitations](../guide/reference/limitations/) lists what doesn't work yet.

## Pick your problem

| Problem | Start with |
| --- | --- |
| Keep shells, builds, and coding agents running after you close the window | [Persistence](../guide/features/persistence/) |
| Start Claude Code or another coding agent in a chat | [Coding agents](../guide/features/coding-agents/) |
| Detach from a Windows session and reattach later, the way tmux works on Linux | [tmux for Windows](tmux-for-windows/) (compares BeagleTerm with tmux in WSL and Zellij) |
| Run persistent shells and coding agents in WSL or on a remote Linux x64 SSH host | [Remoting](../guide/features/remoting/) |
| Forward TCP ports from an SSH workspace (a remote host running a session server) | [Port forwarding](../guide/features/port-forwarding/) |
| Upload files and folders to a remote Linux x64 host | [File transfer](../guide/features/file-transfer/) |
| Answer coding-agent questions and approvals from your phone over Tailscale | [Phone access](../guide/features/phone-access/) |
| Keep an eye on long-running commands and terminals you aren't looking at | [Background tasks and the dock](../guide/features/background-and-dock/) |
| View PowerShell object output as interactive grids | [Live output](../guide/features/live-output/) |
| Run bash commands across Windows and Linux | [Cross-platform bash](../guide/features/bash/) |
| Find out when a coding agent needs your input | [Inbox and attention](../guide/inbox/) (beta) to follow what needs attention; [Agents in BeagleTerm](../guide/features/agents-in-beagleterm/) for how agents show what they're doing |

In the current release, a Windows in-app update stops the local session server and ends local programs. BeagleTerm offers to forward new SSH ports rather than forwarding them by default, and port forwards stop when you close the window.

If you're weighing BeagleTerm against other terminals, multiplexers, shells, or agent CLIs, read [How BeagleTerm compares](../compare/).

## Next step

When you're ready to try BeagleTerm on Windows or Linux x64, install it with the [Install guide](../guide/install/), then run your first session with [Quick start](../guide/first-session/).

## Background Claude checks

If the `claude` CLI is installed on a host running your session server, BeagleTerm uses that CLI's signed-in account and some of its quota for two default background checks. Claude Haiku summarizes quiet terminals running an agent or a program BeagleTerm can't read, and Claude Sonnet checks queued `/claude` messages for separate work; [Privacy](../privacy/#background-claude-checks) explains what's sent and how to turn them off.
