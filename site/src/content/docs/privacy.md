---
title: Privacy and telemetry
description: See what BeagleTerm sends over the network, what its opt-in usage statistics contain, how to turn off its Windows update check, and the open telemetry question about the PowerShell SDK it hosts.
head:
  - tag: title
    content: "Privacy and telemetry: what leaves your machine | BeagleTerm"
---

BeagleTerm sends no usage statistics unless you allow it, and today it sends none even then. It never uploads crash dumps. On Windows, installer and portable copies check GitHub releases for updates 45 seconds after launch and every 6 hours after that, which you can turn off. One third-party dependency, the hosted PowerShell SDK, has not yet been verified to send nothing; see [The hosted PowerShell SDK](#the-hosted-powershell-sdk).

## Telemetry at a glance

| Component | Network contact | When | Control |
| --- | --- | --- | --- |
| Usage statistics | None today. Later, one daily summary to `https://telemetry.dev.standardbeagle.com` | Only if you allow it, and only once a release turns sending on | Off by default; **Settings → Privacy**, `BEAGLE_TELEMETRY=off`, or `DO_NOT_TRACK=1` |
| Feedback (`/feedback`) | GitHub, in your browser | Only when you submit it | You see the whole message first |
| Windows update check | `https://github.com/standardbeagle/beagle-term-releases` | 45 seconds after launch, then every 6 hours | Set `BEAGLE_UPDATE=off` |
| Linux archives, macOS preview builds, and source builds | None for updates | Never | Self-update not enabled |
| Problem reports (`/report`) | None | Never uploaded | Saved locally only |
| Phone web host (`beagle-web`) | Local loopback (`127.0.0.1`); your Tailscale tailnet when you publish it; your phone browser's push service if you turn on notifications | Only if you start and publish it | Off by default; stop or revoke any time |
| Remote hosts and coding-agent CLIs | Hosts and provider APIs you choose | Only when you connect or run them | Managed by your SSH config and CLI accounts |
| Hosted `Microsoft.PowerShell.SDK` | Unverified (pulls in `Microsoft.ApplicationInsights`) | Open question; see below | See [The hosted PowerShell SDK](#the-hosted-powershell-sdk) |

## Usage statistics are off until you say yes

BeagleTerm does not require an account, sign-in, or license key. Sessions, desktop layouts, command history, and agent chat transcripts are stored on the machine that runs the session server.

v1.2.0-beta.1 and earlier have no usage statistics. Later releases can send a small daily summary of how BeagleTerm is used, and only if you allow it.

**Nothing is sent today, even if you say yes.** The service that would receive the summaries is not running, so each finished day is written to a log on your computer and dropped. The one exception is a computer where you set `BEAGLE_TELEMETRY_URL` to a service of your own. A later release will turn sending on, and this page will say so when it does.

**When you are asked.** On first run a card asks "Help improve BeagleTerm?" It can show you exactly what would be sent. Until you answer, nothing is saved or sent. If you choose **No thanks**, you are asked again only if a later major version collects different data.

**When it would be sent.** Once a day, the desktop window sends one summary of the day before over HTTPS. A summary that fails is tried three times at most, then dropped. Session servers on WSL and SSH hosts, and the phone web host, send nothing.

**What a summary contains:**

- a random ID made when you say yes, which is not derived from you or your computer and is replaced every 90 days
- the date
- the BeagleTerm version, release channel, and how it was installed
- the operating system, its major version, and the processor type
- how often you used features from a fixed list, such as WSL sessions, Claude chats, or the file viewer
- how long startup and connections took
- up to 32 errors, each as an error type and the names of BeagleTerm's own functions, plus whether the window crashed

Counts and times are sent as ranges, such as "2-4" or "1-2s", never as exact numbers.

**What it never contains:** commands, terminal output, prompts, file or folder names, paths, repository names, host names, user names, or error messages. BeagleTerm does not upload crash dumps.

Your IP address is visible to Cloudflare, which carries the request, as with any website. The receiving service does not store it, and it deletes each summary after 90 days. It keeps totals of installs, features, timings, and errors per day, version, and operating system, without the ID.

**Your controls.** **Settings → Privacy** has the switch, a preview, a log of every summary, **Reset id**, and **Delete my data**. To rule statistics out completely, set `BEAGLE_TELEMETRY=off` or `DO_NOT_TRACK=1`. Either one overrides an earlier yes. Every field is listed in [Usage statistics and feedback](https://github.com/standardbeagle/beagle-term/blob/main/docs/privacy/telemetry.md).

## Feedback you send

`/feedback`, `bctl feedback`, and **Send feedback** in Settings open a form that shows the whole message before it goes anywhere. For now it opens a GitHub issue in your browser, and nothing is filed until you submit it there. GitHub issues are public. Diagnostics are added only if you tick the box.

## The update check

On Windows, per-user installs (`Setup.exe`) and portable zip installs check for updates 45 seconds after launch and every 6 hours after that:

- The app queries recent releases on `https://github.com/standardbeagle/beagle-term-releases` over HTTPS and fetches the feed for its channel (`releases.<channel>.json`) along with its detached ECDSA P-256 / SHA-256 signature (`.sig`).
- No personal identifier is added by BeagleTerm; GitHub receives standard HTTPS request metadata (such as IP address and user agent).
- The update package is not downloaded or installed automatically. You confirm before downloading it and again before restarting.

To turn update checks off, set the environment variable `BEAGLE_UPDATE` to `off` for your user and restart BeagleTerm. In a Windows terminal:

```powershell
setx BEAGLE_UPDATE off
```

You can also point the updater at your own HTTPS feed directory with `BEAGLE_UPDATE_URL` (the feed must still be signed). Linux archives, macOS preview builds, and builds from source do not run update checks. See the [auto-update reference](../guide/reference/auto-update/) and the [environment variables reference](../guide/reference/environment/).

## Problem reports stay on your machine

When you run `/report`, `bctl report`, or choose **Report a problem…** (the **≡** menu, or **Settings → General**), BeagleTerm builds a preview of the diagnostics in the window and saves `report.md` and `state.json` into a `reports/` folder inside the app's data directory (keeping the newest 20 reports).

- **Hide my user name, home folder, host name, tokens, e-mail and IP addresses** is checked by default.
- BeagleTerm never uploads a problem report. Nothing leaves your machine unless you attach the saved files to a GitHub issue or email them yourself.

See [Problem report](../guide/reference/problem-report/).

## The phone web host

The optional web host (`beagle-web`) does not run until you start it.

- It listens only on loopback (`127.0.0.1`).
- Pressing **Publish on my tailnet** runs `tailscale serve --bg --https=8443`, making the web host reachable only to devices signed into your own Tailscale tailnet.
- BeagleTerm operates no cloud relay or central pairing server. Page traffic stays between your paired device and your computer over your tailnet.
- If you turn on notifications on the phone, each one is delivered through the push service of the phone's browser (Apple, Google or Mozilla). The payload is encrypted for your device, so the push service sees that a notification was sent but not what it says.
- Pairing requires an explicit approval on your computer, and **Revoke** cuts off a paired device immediately.

See [Phone access](../guide/features/phone-access/).

## Connections you start

These features make network connections when you use them:

- **SSH sessions:** `/workspace` and `/ssh` connect directly to the remote hosts you name using your SSH config and keys. See [Remoting](../guide/features/remoting/).
- **Coding-agent CLIs:** `/claude`, `/acp`, and bare agent CLIs you run at a prompt talk directly to their own vendors' APIs using the CLI and account you configured. Those requests follow each provider's privacy policy. See [Coding agents](../guide/features/coding-agents/).
- **PowerShell modules:** If you install modules from the PowerShell Gallery, PowerShell contacts the gallery directly.

## The hosted PowerShell SDK

:::caution[Open question: not yet verified]
BeagleTerm hosts `Microsoft.PowerShell.SDK`, which transitively references `Microsoft.ApplicationInsights` (version `2.22.0` in the project lockfiles). BeagleTerm does not currently set `POWERSHELL_TELEMETRY_OPTOUT` when starting its session server, and it has not yet been verified whether the hosted SDK sends any telemetry in this configuration.

Until that behaviour is verified, or BeagleTerm sets `POWERSHELL_TELEMETRY_OPTOUT=1` and confirms no outbound traffic, this page does not claim zero telemetry from third-party libraries. To set PowerShell's opt-out variable yourself, run `setx POWERSHELL_TELEMETRY_OPTOUT 1` on Windows, or add `export POWERSHELL_TELEMETRY_OPTOUT=1` to your shell profile on Linux, before BeagleTerm's session server starts. A session server that is already running keeps the environment it started with.
:::

<!-- NEEDS SOURCE: Verify whether the hosted Microsoft.PowerShell.SDK emits Microsoft.ApplicationInsights telemetry when BeagleTerm does not set POWERSHELL_TELEMETRY_OPTOUT, or set POWERSHELL_TELEMETRY_OPTOUT=1 in BeagleTerm and confirm with a network capture before removing this open note. -->
