---
title: BeagleTerm use cases
description: "Find the BeagleTerm setup for your problem: keep Claude Code running after you close the terminal, run it over SSH or in WSL, or answer it from your phone."
head:
  - tag: title
    content: BeagleTerm use cases - coding agents, SSH, WSL and phone
---

These BeagleTerm use cases start from the problem you want to solve: keeping Claude Code and other coding agents running after you close the window, running them in WSL or over SSH, or answering them from a phone. Each entry links to the guide that covers the setup, the commands to run, and what does not work today.

## Use-case guides

| Problem | Guide | What it covers |
| --- | --- | --- |
| Get tmux-style persistent sessions on Windows | [tmux for Windows](tmux-for-windows/) | Compares tmux inside WSL, Zellij on Windows, and BeagleTerm's session server: when to pick each, and how BeagleTerm answers tmux commands for agent teams. |

## Setups covered in the user guide

These guide pages cover the other common setups:

| Goal | Start with |
| --- | --- |
| Keep shells, builds, and coding agents running after you close the window | [Persistence](../guide/features/persistence/) and [Coding agents](../guide/features/coding-agents/) |
| Run shells and coding agents inside WSL or over SSH, with automatic port forwarding on SSH | [Remoting](../guide/features/remoting/), [Port forwarding](../guide/features/port-forwarding/), and [File transfer](../guide/features/file-transfer/) |
| Answer agent questions and approvals from a phone over Tailscale | [Phone access](../guide/features/phone-access/) |
| Track several background terminals and agents at once | [Agents in BeagleTerm](../guide/features/agents-in-beagleterm/) and [Background tasks and the dock](../guide/features/background-and-dock/) |
| Work with PowerShell object output as interactive grids on a bash-first prompt | [Live output](../guide/features/live-output/) and [Cross-platform bash](../guide/features/bash/) |
| Compare BeagleTerm with other terminals, multiplexers, shells, and agent CLIs | [How BeagleTerm compares](../compare/) |

## Next step

To try BeagleTerm on Windows 11 or Linux x64, follow the [Install guide](../guide/install/), then [Your first session](../guide/first-session/).
