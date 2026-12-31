---
title: Privacy and telemetry
description: What BeagleTerm sends over the network, how to turn off update checks and background Claude calls, and which third-party components are still unverified.
head:
  - tag: title
    content: "Privacy and telemetry: what leaves your machine | BeagleTerm"
---

Released builds send no usage statistics or crash reports, though installed packages run [an update check](#the-update-check) against GitHub. Where the `claude` CLI is installed, [two background Claude checks](#background-claude-checks) also send terminal or chat excerpts through your signed-in account by default. Whether [the hosted PowerShell SDK or Windows WebView2](#the-hosted-powershell-sdk) sends telemetry hasn't been verified yet.

## Telemetry at a glance

| Component | Network contact | When | Control |
| --- | --- | --- | --- |
| BeagleTerm usage statistics and crash reports | None | Never in released builds | Nothing to turn off |
| Windows update check | `github.com` (`standardbeagle/beagle-term-releases`), possibly `api.github.com`; full list unverified | 45 seconds after launch, then every 6 hours | `BEAGLE_UPDATE=off` |
| Linux and macOS update check (installed archives) | GitHub Releases API (`api.github.com`) | Same schedule; never downloads | `BEAGLE_UPDATE=off` |
| Source builds | None for updates | Never | Update check not enabled |
| Background terminal state summary | Visible terminal text via your `claude` CLI (Claude Haiku); on by default | A coding agent or unreadable program that hasn't reported its state for 10 minutes or at all, 5 seconds after its screen stops changing | `BEAGLE_STATE_SUMMARIZER=off` |
| Background separate-work check in `/claude` | Waiting message and recent chat via your `claude` CLI (Claude Sonnet); on by default | When you send a message while Claude is still working | **Separate work** in chat header, **Settings > Shell > Separate work in /claude**, or `BEAGLE_THREAD_JUDGE=off` |
| Problem reports (`/report`) | None | Never uploaded | Saved locally only |
| Phone web host (`beagle-web`) | Loopback (`127.0.0.1`); your Tailscale tailnet when published; phone browser push service if notifications are on | Only for the features you turn on | Off by default; stop, unpublish, turn off notifications, or **Revoke** any time |
| Remote hosts and coding-agent CLIs | Hosts and provider APIs you choose | When you connect, run an agent, or an agent continues after a restart | SSH config, CLI accounts, and **Continue after an upgrade** |
| Hosted `Microsoft.PowerShell.SDK` | Unverified (pulls in `Microsoft.ApplicationInsights` `2.23.0`) | Unknown; traffic not captured | `POWERSHELL_TELEMETRY_OPTOUT=1` (unverified); see [below](#the-hosted-powershell-sdk) |
| Microsoft WebView2 (Windows window rendering) | Unverified | Unknown; traffic not audited | None known |

## Usage statistics are switched off

BeagleTerm doesn't require an account, sign-in, or license key, and it has no crash-upload feature. The code has an opt-in usage-statistics feature, but it's switched off in every released build, so it never asks, counts, stores, or sends anything.

## Where your data is stored

BeagleTerm stores your sessions, desktop layouts, command history, and chat transcripts on the machine running the **session server** (the background program that keeps terminals and chats alive when you close the window). For local work that's your own computer, and for a WSL or SSH workspace it's that remote host. That covers storage only; screen and chat excerpts can still leave via the [background Claude checks](#background-claude-checks).

## Background Claude checks

Where the `claude` CLI is installed, BeagleTerm runs two background checks by default; neither runs without it. Each runs with no tools on the session server's host, using your signed-in Claude account and some of its quota.

- **Guessing what a quiet terminal is doing:** This runs only for terminals running an agent CLI or an unreadable program that hasn't reported its state for 10 minutes or at all. After the screen changes and stays still for 5 seconds, BeagleTerm sends up to the bottom 60 rows and 6,000 characters of visible text to **Claude Haiku** and shows an "inferred" title. Stored secrets and text shaped like a key, token, or password are removed first, though redaction can't catch everything. It runs at most once per terminal every 2 minutes and 30 times an hour per host. Turn it off with `BEAGLE_STATE_SUMMARIZER=off` in the session server's environment.
- **Spotting separate work in a `/claude` chat:** If you send a message while Claude is still working, **Claude Sonnet** checks whether it starts a separate job. BeagleTerm then asks you (default **Ask me**) whether to run it in its own thread. It sends your waiting message up to 8,000 characters, your last four messages up to 200 characters each, and the last 400 characters of Claude's last message. Stored secrets are removed first. Turn it off per project with **Separate work** in the chat header, globally in **Settings > Shell > Separate work in /claude**, or per host with `BEAGLE_THREAD_JUDGE=off`. On SSH and WSL hosts, the setting and the chat header are the switches known to work for this check.
- **Typing hint (off by default):** If you turn on **Settings > Shell > Hint while you type in /claude**, it sends text you've typed but not sent to your Claude account a second after you pause, using some quota.

### Setting a variable for the session server

A running session server keeps the environment it started with, and closing the window leaves it running. **Close all** in the top-left **≡** menu asks first, stops local sessions and the local session server, and exits, so let local terminal work finish first.

- **Windows:** Run `setx BEAGLE_STATE_SUMMARIZER off` or `setx BEAGLE_THREAD_JUDGE off` (or another `setx NAME value`), choose **Close all**, then reopen BeagleTerm from the Start menu or a new shell.
- **Linux or macOS:** Choose **Close all**, then run `export BEAGLE_STATE_SUMMARIZER=off` or `export NAME=value` in the same shell that then starts BeagleTerm. We haven't tested desktop-menu launches with shell-profile exports.
- **SSH or WSL hosts:** BeagleTerm starts the session server in a plain non-interactive shell, so an export in `~/.bashrc` may not reach it; no method there has been tested.

## The update check

Installed packages check GitHub for updates 45 seconds after launch and every 6 hours after that. Builds run from source never check.

- **Windows (`Setup.exe` and portable zip):** BeagleTerm passes `https://github.com/standardbeagle/beagle-term-releases` to its updater over HTTPS. The updater fetches the signed feed `releases.<channel>.json` (one feed per release channel) and its detached `.sig` signature; only the feed is signed, not the release as a whole. The updater library may also contact `api.github.com`; we haven't captured traffic to list every host. GitHub receives standard HTTPS request metadata such as your IP address and user agent.
- **Download and install timing on Windows:** Checks read the release list and signed feed on their own; the update package downloads only when you ask. In the current release, let any script that shouldn't run twice finish first. A downloaded update installs at the next start even without clicking restart, stopping the local session server and ending local programs. Afterward, plain shells and resumable agent chats reopen. In the current release only, builds, tests, and dev servers also start again from the beginning when BeagleTerm knows their starting folder, except publish or push commands. Setting `BEAGLE_AUTO_RESTART` to `off` stops both from reopening or starting again. In the next beta, updates wait for your click, normally keep local programs running, and leave ended builds, tests, and dev servers stopped until you choose **Run again**.
- **Linux and macOS (installed archives only):** BeagleTerm queries `https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=20` on the same schedule and shows available updates and the upgrade command without downloading anything.

To stop update checks, set `BEAGLE_UPDATE` to `off` (case-insensitive) and restart BeagleTerm.

On Windows:

```powershell
setx BEAGLE_UPDATE off
```

On Linux or macOS, run this in the same shell that then starts BeagleTerm:

```sh
export BEAGLE_UPDATE=off
```

You can also point `BEAGLE_UPDATE_URL` at your own HTTPS feed directory; the feed must still be signed. See the [auto-update reference](../guide/reference/auto-update/) and the [environment variables reference](../guide/reference/environment/).

## Problem reports stay on your machine

Running `/report`, `bctl report` (which needs a running window), or **Report a problem…** in the **≡** menu or **Settings > General** previews diagnostics in the window. It saves `report.md` and `state.json` in `%LOCALAPPDATA%\beagle-term\reports` on Windows or `~/.local/share/beagle-term/reports` on Linux, keeping the newest 20 reports.

- **Hide my user name, home folder, host name, tokens, e-mail and IP addresses** is checked by default for both files. Because redaction recognizes patterns, read the report before sharing it.
- BeagleTerm never uploads a problem report. Nothing leaves your machine unless you attach the saved files to a GitHub issue or email them yourself.

See [Problem report](../guide/reference/problem-report/).

## The phone web host

The optional web host (`beagle-web`) doesn't run until you start it.

- It listens only on loopback (`127.0.0.1`) when you start it.
- Pressing **Publish on my tailnet** runs `tailscale serve --bg --https=8443`, limiting access to devices on your Tailscale tailnet.
- BeagleTerm runs no relay or pairing server; pairing happens on your computer, and page traffic travels over your tailnet.
- If you enable phone notifications, each one goes through the phone browser's push service (Apple, Google, or Mozilla). The payload is encrypted for your device, so the push service sees that a notification was sent, not what it says.
- Pairing requires an explicit approval on your computer, and **Revoke** cuts off a paired device immediately.

See [Phone access](../guide/features/phone-access/).

## Connections you start

- **SSH sessions:** `/workspace` and `/ssh` connect directly to the remote hosts you name using your SSH config and keys. See [Remoting](../guide/features/remoting/).
- **Coding-agent CLIs:** `/claude`, `/acp`, and bare agent CLIs you run at a prompt talk directly to their own vendors' APIs using the CLI and account you configured. Those requests follow each provider's privacy policy. After a planned restart or update, a cut-off agent is told to continue if its chat can resume, so its provider gets a request without a new command. Turn that off in **Settings > Agent chats > Continue after an upgrade** (on by default). See [Coding agents](../guide/features/coding-agents/).
- **PowerShell modules:** Installing modules from the PowerShell Gallery, or searching and downloading them in the Modules panel, contacts the gallery directly.
- **HTTP and database panels:** These panels connect to the addresses you give them.
- **Projects pages (beta):** These pages query GitHub through your own `gh` command if it's installed and signed in, and BeagleTerm never sees that login.

## The hosted PowerShell SDK

:::caution[Open question: not yet verified]
BeagleTerm hosts `Microsoft.PowerShell.SDK`, which pulls in `Microsoft.ApplicationInsights` (version `2.23.0` in the lockfiles). BeagleTerm doesn't set `POWERSHELL_TELEMETRY_OPTOUT` when starting its session server, and nobody has captured traffic to verify whether the hosted SDK sends telemetry.

To try PowerShell's opt-out variable yourself, follow [Setting a variable for the session server](#setting-a-variable-for-the-session-server) with `setx POWERSHELL_TELEMETRY_OPTOUT 1` on Windows or `export POWERSHELL_TELEMETRY_OPTOUT=1` on Linux or macOS. We haven't verified whether that suppresses outbound traffic from the hosted SDK.
:::

On Windows, BeagleTerm also renders its window using Microsoft's WebView2, whose outbound network behavior hasn't been audited here either.

<!-- NEEDS SOURCE: Verify whether the hosted Microsoft.PowerShell.SDK emits Microsoft.ApplicationInsights telemetry when BeagleTerm does not set POWERSHELL_TELEMETRY_OPTOUT, or set POWERSHELL_TELEMETRY_OPTOUT=1 in BeagleTerm and confirm with a network capture before removing this open note. -->
