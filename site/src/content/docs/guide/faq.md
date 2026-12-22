---
title: BeagleTerm FAQ
sidebar:
  label: FAQ
description: "Short answers about BeagleTerm: supported platforms, release status, the Apache-2.0 license, what survives a restart, whether it has a model, and what it sends."
head:
  - tag: title
    content: BeagleTerm FAQ - platforms, license, agents, privacy
---

BeagleTerm is a free, Apache-2.0 beta terminal for Windows 11 and Linux x64 (macOS preview) that keeps local, WSL, and Linux x64 SSH sessions running after you close the window. It brings no AI model of its own and sends no usage statistics unless you allow it.

## Which platforms does BeagleTerm support?

BeagleTerm ships as a desktop client for **Windows 11 x64** (self-updating installer and portable zip) and **Linux x64** (release archive requiring the .NET 10 runtime and WebKitGTK 4.1). **macOS** (Apple silicon and Intel) is an unsigned preview that has not been tested on a Mac yet and has no archive in the current beta.

Remote hosts connected with `/wsl` or `/workspace` must be **Linux x64**. ARM64 remote hosts are not supported yet. See [Install](../install/) and [Limitations](../reference/limitations/).

## Is there a stable release?

Not yet. BeagleTerm is currently in beta on the [beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases) repository. Because GitHub's `releases/latest` URL skips prereleases, install links name the current beta release directly until the first stable tag ships. Winget manifests are also generated only for stable releases.

## Is BeagleTerm open source?

Yes. BeagleTerm is licensed under the **Apache License 2.0**. Its vendored terminal emulator (`third_party/XTerm.NET`) keeps its **MIT** license, and its patched `Photino.Native` library keeps its **Apache-2.0** license. No account or subscription is required to install or use BeagleTerm.

## Does BeagleTerm replace tmux?

For keeping local, WSL, and Linux x64 SSH sessions alive when you close the window, yes. BeagleTerm runs its own session server on each host and deploys it for you on `/wsl` and `/workspace` connections, so you install nothing on the remote host. A raw `/ssh` terminal has no session server, and for macOS or ARM remote hosts you still need tmux.

You can still use tmux alongside BeagleTerm. `/ssh user@host` opens a raw SSH terminal where you can attach to an existing tmux session as usual. Inside BeagleTerm terminals, `TMUX` and `TMUX_PANE` are also set and a built-in tmux compatibility layer answers commands such as `split-window`, `send-keys`, and `capture-pane` so tools like Claude Code agent teams open real BeagleTerm tiles. See [tmux for Windows](../../use/tmux-for-windows/), [Persistence](../features/persistence/), and [Compare multiplexers](../../compare/multiplexers/).

## Does BeagleTerm include an AI model?

No. BeagleTerm has no built-in model and sells no model access. You bring the coding-agent CLIs you already use and their own accounts.

BeagleTerm hosts them in chats owned by the session server (`/claude`, and `/acp` for GitHub Copilot CLI, Antigravity, opencode, Codex, Cursor, or any ACP agent) or recognizes agent CLIs such as `claude`, `codex`, `gemini`, `opencode`, `copilot`, and `goose` running at a shell prompt ([Coding agents](../features/coding-agents/) has the full list). It also ships an MCP server (`bctl mcp`) and an agent plugin so agents can read terminals, run background operations, and post notices and questions to the Inbox. See [Coding agents](../features/coding-agents/) and [Compare agent CLIs](../../compare/agent-clis/).

## What survives closing the window or a restart?

- **Closing the window or detaching a tab (`Ctrl+W`):** Every shell, build, and agent chat the session server owns keeps running. Reopening BeagleTerm or reattaching from the **Detached** list repaints the live screen.
- **Restarting the session server or rebooting the host:** Running processes stop. Applying an in-app update on Windows restarts the local session server, so it has the same effect. Command history, desktop layout, and agent chat transcripts stay on disk on the host that ran them. Chats reopen read-only. **Resume** continues the conversation where the provider supports it (Claude Code, ACP agents that advertise `loadSession`); otherwise **Start over** opens a new conversation.
- **Transcript retention:** Transcripts are not deleted by age or size. Once a live transcript file reaches 8 MB (`BEAGLE_TRANSCRIPT_FILE_BYTES`), older lines move into a `.archive` file.
- **What does not persist:** Port forwards end when the window closes, and raw `/ssh` or `/docker` terminals have no session server.

See [Persistence](../features/persistence/).

## Why does Windows SmartScreen warn on install?

The Windows installers are not signed with an Authenticode certificate yet, so Windows SmartScreen warns the first time you run `BeagleTerm-beta-win-Setup.exe`. Every release publishes `SHA256SUMS` so you can verify the download before running it, and the in-app update feed is signed with an ECDSA P-256 / SHA-256 key pinned in the app. See [Troubleshooting](../troubleshooting/#windows-smartscreen-warning) and [Auto-update](../reference/auto-update/).

## Does BeagleTerm send telemetry?

Not unless you allow it, and today not even then. v1.2.0-beta.1 has no usage statistics. Later releases ask once whether they may send a daily summary: which features you used, how long startup and connections took, and which errors occurred, under a random ID. It never includes commands, output, prompts, paths, or names. The service that would receive it is not running yet, so nothing is sent for now. `BEAGLE_TELEMETRY=off` or `DO_NOT_TRACK=1` rules it out completely.

On Windows installs, BeagleTerm checks for updates by listing releases of `github.com/standardbeagle/beagle-term-releases` 45 seconds after launch and then every 6 hours. Disable it with `BEAGLE_UPDATE=off`. Problem reports are saved locally and never uploaded.

Whether the hosted PowerShell SDK sends telemetry has not been verified. BeagleTerm hosts `Microsoft.PowerShell.SDK`, which pulls in `Microsoft.ApplicationInsights` transitively, and BeagleTerm does not set `POWERSHELL_TELEMETRY_OPTOUT`. See [Privacy and telemetry](../../privacy/) for the full breakdown.

## Do I need the window open to run commands or agents?

No. Because the session server owns your terminals, agent chats, and background operations, work keeps running with the window closed. You can start, list, wait on, and cancel background jobs with `bctl op`, drive terminals with `bctl term`, or expose those operations over `bctl mcp` without an open window. If you enable the optional `beagle-web` host over Tailscale, you can also read and answer waiting agents from your phone. See [Background tasks and the dock](../features/background-and-dock/) and [Phone access](../features/phone-access/).
