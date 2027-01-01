---
title: BeagleTerm FAQ
sidebar:
  label: FAQ
description: "Short answers about BeagleTerm: supported platforms, release status, the Apache-2.0 license, what survives a restart, whether it has a model, and what it sends."
head:
  - tag: title
    content: BeagleTerm FAQ - platforms, license, agents, privacy
---

BeagleTerm is a free, open-source terminal in beta for Windows 11 and Linux x64, with a macOS preview. A background **session server** owns your shells, builds, and coding-agent chats on each host, so they keep running after you close the window. It includes no AI model and sends no usage statistics (see [telemetry](#does-beagleterm-send-telemetry) for what leaves your machine).

## Which platforms does BeagleTerm support?

Desktop clients run on Windows 11 x64 and Linux x64, with an untested macOS preview; remote session servers run on Linux x64.

- **Windows 11 x64:** It ships as a self-updating installer (`Setup.exe`) and a portable zip; the current beta needs the .NET 10 x64 runtime. `Setup.exe` downloads Microsoft's system-wide installer if missing (expect an admin prompt for that step only), and the zip needs the [.NET 10 runtime](https://dotnet.microsoft.com/download/dotnet/10.0) first. BeagleTerm installs per user without admin rights, and the next beta bundles the runtime.
- **Linux x64:** It ships with a bundled .NET runtime and requires WebKitGTK 4.1 and `libnotify4`.
- **macOS (Apple silicon and Intel):** Unsigned preview archives ship in the current beta, though they haven't been tested on a Mac yet.
- **Remote hosts:** `/wsl` opens a WSL distribution and `/workspace user@host` opens an SSH host. Both must be Linux x64, because BeagleTerm runs its session server there. ARM64 hosts aren't supported yet, though plain `/ssh` terminals work there.

See [Install](../install/) and [Limitations](../reference/limitations/).

## Is there a stable release?

Not yet: BeagleTerm is still in beta on the [beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases/releases) repository. Because GitHub's `releases/latest` URL skips prereleases, install links name the current beta directly until the first stable tag ships. There's no `winget install` yet, because winget manifests are generated only for stable releases.

## Is BeagleTerm open source?

Yes, BeagleTerm is licensed under the **Apache License 2.0**, and you don't need an account or subscription to install or use it. Its vendored terminal emulator (`third_party/XTerm.NET`) keeps its **MIT** license, and its patched `Photino.Native` library keeps its **Apache-2.0** license.

## Does BeagleTerm replace tmux?

Yes, for local terminals and for Linux x64 hosts you open with `/wsl` or `/workspace user@host`. BeagleTerm uploads and runs its session server on those hosts, so sessions survive closing the window or losing the connection. A plain `/ssh user@host` terminal puts nothing on the remote machine, so it offers no disconnect protection; use tmux there and on macOS or ARM remote hosts.

You can still attach to a real tmux session over `/ssh user@host`. Separately, BeagleTerm's built-in tmux compatibility layer answers tmux commands itself inside its terminals. It sets `TMUX` and `TMUX_PANE` and handles commands like `split-window`, `send-keys`, and `capture-pane` so tools such as Claude Code agent teams open real BeagleTerm panes. Turn it off with `BEAGLE_FAKE_TMUX=off`. See [tmux for Windows](../../use/tmux-for-windows/), [Persistence](../features/persistence/), and [Compare multiplexers](../../compare/multiplexers/).

## Does BeagleTerm include an AI model?

No, it has no built-in model and sells no model access. You bring the coding-agent CLIs you already use and their accounts.

To keep chats running when the window closes, the session server hosts `/claude` for Claude Code and `/acp` for Agent Client Protocol CLIs: GitHub Copilot CLI, Antigravity, opencode, Codex, or Cursor. You can also run a coding-agent CLI directly in a shell. BeagleTerm's `bctl` tool ships a Model Context Protocol server, `bctl mcp`, and an agent plugin so agents can read terminals, run background jobs, and post notices and questions to the Inbox (beta). Where `claude` is installed, two background features use your account and quota by default; see [telemetry](#does-beagleterm-send-telemetry) for what they send and how to turn them off. See [Coding agents](../features/coding-agents/) and [Compare agent CLIs](../../compare/agent-clis/).

## What survives closing the window or a restart?

Closing the window keeps your shells, builds, and agent chats running; stopping the server or rebooting ends running processes.

- **Closing the window or a tab:** The session server stays running, so terminals, command-bar commands, and chats reconnect live when you reopen. In a focused terminal, `Ctrl+W` goes to the program inside it. Elsewhere, `Ctrl+W` closes the tab (asking first if anything runs), which stays in the sidebar under **Closed here** with its work running. There, `⟳` reattaches and `⏻` shuts it down.
- **Plain `/ssh`, `/docker`, and port forwards:** Plain `/ssh` and `/docker` clients survive closing the window, though `/ssh` ends when the network connection drops. Port forwards stop with the window; reopening restores ports you forwarded by hand or marked **Always**, once BeagleTerm detects them again.
- **Stopping, replacing, or updating:** A plain stop ends the server's processes. Replacing restarts the host's server with the new version, ending them too. In the current beta, a Windows update stops the local server, and a downloaded update installs on next launch even if you didn't click restart. The next beta waits for your click and normally keeps the local server running. Unless `BEAGLE_AUTO_RESTART=off`, shells reopen in their folder and resumable chats (Claude Code or `/acp` agents that reload saved sessions) reopen, telling working agents to continue. In the current beta, auto-restart also reruns builds, tests, and dev servers if BeagleTerm knows their folder, unless they publish or push. Let scripts that must not run twice finish first; the next beta offers **Run again** instead.
- **Live upgrades:** On Linux and Windows, a live upgrade hands terminals over to the new server. `/acp` chats and command-bar commands stop, after asking. `/claude` chats keep running on Windows, and stop and resume on Linux in the current beta.
- **Rebooting:** A host reboot ends every running process, leaving history, layout, and transcripts on disk on that host. Unless `BEAGLE_AUTO_RESTART=off`, only resumable chats reopen automatically, with nothing sent. Non-resumable chats and any chat after a crash reopen read-only with **Resume** or **Start over**. Transcripts aren't deleted by age or size; past 8 MB (`BEAGLE_TRANSCRIPT_FILE_BYTES`), older lines move to `.archive`.

See [Persistence](../features/persistence/) for live-upgrade and recovery details.

## Why does Windows SmartScreen warn on install?

Windows SmartScreen warns because the Windows installer (`BeagleTerm-beta-win-Setup.exe`) isn't signed with an Authenticode certificate yet. See [Troubleshooting](../troubleshooting/#windows-smartscreen-warning) for getting past the warning and [Auto-update](../reference/auto-update/) for how updates work.

## Does BeagleTerm send telemetry?

BeagleTerm sends no usage statistics. Its built-in usage-statistics feature is switched off in every released build, so it never asks, counts, or sends anything. Problem reports stay local, and BeagleTerm's own code includes no third-party analytics SDK.

- **Update checks:** Packages check `github.com/standardbeagle/beagle-term-releases` and its signed update feed 45 seconds after launch and every 6 hours. Windows downloads updates only when you ask; Linux and macOS packages only say an update exists. Turn this off with `BEAGLE_UPDATE=off`.
- **Background `claude` CLI calls:** Where `claude` is installed, two tool-free features use your account and quota by default after stripping stored secrets (which can't catch everything). For a quiet terminal running an agent CLI or a program BeagleTerm can't read, BeagleTerm sends its visible text (up to 60 rows, 6,000 characters) to Claude Haiku for its title; turn it off with `BEAGLE_STATE_SUMMARIZER=off`. When a `/claude` message waits behind a running turn, BeagleTerm sends it with a little of the chat to Claude Sonnet to spot separate work. Turn it off for that project with **Separate work** in the chat's header, or for the whole host with `BEAGLE_THREAD_JUDGE=off`. See [Privacy and telemetry](../../privacy/) for exact limits.
- **Hosted PowerShell SDK (unverified):** BeagleTerm hosts `Microsoft.PowerShell.SDK`, which pulls in `Microsoft.ApplicationInsights` 2.23.0 transitively, and doesn't set `POWERSHELL_TELEMETRY_OPTOUT`. Nobody has captured the network traffic yet to verify whether the hosted SDK sends telemetry.
- **On-demand features:** The Modules panel queries the PowerShell Gallery, HTTP and database panels contact addresses you enter, and Projects (beta) asks GitHub through your own `gh` CLI without BeagleTerm seeing that login.

The session server reads these variables at startup:

- **Windows:** Run `setx NAME value`; when you start BeagleTerm again, launch it from the Start menu or a new shell.
- **Linux:** Run `export NAME=value` in the shell that starts BeagleTerm.

Then choose **Close all** in the `≡` menu, which ends local work, and start BeagleTerm again. On SSH or WSL hosts, `~/.bashrc` may not reach the server's non-interactive shell; no method has been tested there.

## Do I need the window open to run commands or agents?

No: while the session server runs, your work keeps going and you can control it from the command line. Use `bctl op` to start, list, wait on, and cancel background jobs, `bctl term` to drive terminals, or `bctl mcp` to expose them to agents. For the optional `beagle-web` host over Tailscale, see [Phone access](../features/phone-access/); for background jobs, see [Background tasks and the dock](../features/background-and-dock/).
