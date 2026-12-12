---
title: Use cases
description: Find the BeagleTerm setup for your problem: keep Claude Code running, run it over SSH or in WSL, answer it from a phone, or run agents in parallel. Pick one.
head:
  - tag: title
    content: BeagleTerm use cases - coding agents, SSH, WSL and phone
---

Pick the problem you are trying to solve. Each entry below points to the walkthrough or guide that covers the setup, the commands to run, and what does not work today.

## Use-case guides

| Problem | Guide | What it covers |
| --- | --- | --- |
| Get tmux-style persistent sessions on Windows | [tmux for Windows](tmux-for-windows/) | Compares tmux inside WSL, Zellij on Windows, and BeagleTerm's session server, including when to pick each and how BeagleTerm answers tmux commands for agent teams. |

## Related workflows in the user guide

Dedicated use-case pages for the workflows below are planned; until they publish, these guide pages cover the same setups:

| Goal | Start with |
| --- | --- |
| Keep shells, builds, and coding agents running after you close the window | [Persistence](../guide/features/persistence/) and [Coding agents](../guide/features/coding-agents/) |
| Run shells and coding agents inside WSL or over SSH with automatic port forwarding | [Remoting](../guide/features/remoting/), [Port forwarding](../guide/features/port-forwarding/), and [File transfer](../guide/features/file-transfer/) |
| Answer agent questions and approvals from a phone over Tailscale | [Phone access](../guide/features/phone-access/) |
| Track several background terminals and agents at once | [Agents in BeagleTerm](../guide/features/agents-in-beagleterm/) and [Background tasks and the dock](../guide/features/background-and-dock/) |
| Work with PowerShell object output as interactive grids on a bash-first prompt | [Live output](../guide/features/live-output/) and [Cross-platform bash](../guide/features/bash/) |
| Compare BeagleTerm with other terminals, multiplexers, shells, and agent CLIs | [How BeagleTerm compares](../compare/) |

## Next step

If you are ready to try BeagleTerm on Windows 11 or Linux x64, follow the [Install guide](../guide/install/) and then [Your first session](../guide/first-session/).
