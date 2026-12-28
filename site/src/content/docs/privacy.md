---
title: Privacy and telemetry
description: See what BeagleTerm sends over the network, how to turn off its update check, and the open telemetry question about the PowerShell SDK it hosts.
head:
  - tag: title
    content: "Privacy and telemetry: what leaves your machine | BeagleTerm"
---

BeagleTerm's own code contains no analytics, usage tracking, or crash-upload SDK. BeagleTerm packages for Windows, Linux and macOS check GitHub for updates 45 seconds after launch and every 6 hours thereafter. You can turn off these checks. One third-party dependency, the hosted PowerShell SDK, has not yet been verified to send nothing; see [The hosted PowerShell SDK](#the-hosted-powershell-sdk).

## Telemetry at a glance

| Component | Network contact | When | Control |
| --- | --- | --- | --- |
| BeagleTerm analytics and crash reporting | None (there are none, and no account) | Never | Nothing to turn off |
| Windows update check | `https://github.com/standardbeagle/beagle-term-releases` | 45 seconds after launch, then every 6 hours | Set `BEAGLE_UPDATE=off` |
| Linux and macOS update check (installed archives only, shows the upgrade command without downloading the update) | `https://api.github.com/repos/standardbeagle/beagle-term-releases/releases` | 45 seconds after launch, then every 6 hours | Set `BEAGLE_UPDATE=off` |
| Source builds | None for updates | Never | Update check not enabled |
| Problem reports (`/report`) | None | Never uploaded | Saved locally only |
| Phone web host (`beagle-web`) | Local loopback (`127.0.0.1`); your Tailscale tailnet when you publish it; your phone browser's push service if you turn on notifications | Only if you start and publish it | Off by default; stop or revoke any time |
| Remote hosts and coding-agent CLIs | Hosts and provider APIs you choose | Only when you connect or run them | Managed by your SSH config and CLI accounts |
| Hosted `Microsoft.PowerShell.SDK` | Unverified (pulls in `Microsoft.ApplicationInsights`) | Open question; see below | See [The hosted PowerShell SDK](#the-hosted-powershell-sdk) |

## No analytics in BeagleTerm's own code

BeagleTerm does not require an account, sign-in, or license key, and its own code has no analytics, usage tracking, or crash upload. Sessions, desktop layouts, command history, and agent chat transcripts are stored on the machine that runs the session server.

## The update check

On Windows, per-user installs (`Setup.exe`) and portable zip installs check for updates 45 seconds after launch and every 6 hours after that:

- The app queries recent releases on `https://github.com/standardbeagle/beagle-term-releases` over HTTPS and fetches the feed for its channel (`releases.<channel>.json`) along with its detached ECDSA P-256 / SHA-256 signature (`.sig`).
- No personal identifier is added by BeagleTerm; GitHub receives standard HTTPS request metadata (such as IP address and user agent).
- The update package is not downloaded or installed automatically. You confirm before downloading it and again before restarting.

To turn update checks off, set the environment variable `BEAGLE_UPDATE` to `off` for your user and restart BeagleTerm. In a Windows terminal:

```powershell
setx BEAGLE_UPDATE off
```

You can also point the updater at your own HTTPS feed directory with `BEAGLE_UPDATE_URL` (the feed must still be signed). Installed Linux and macOS archives check `https://api.github.com/repos/standardbeagle/beagle-term-releases/releases` on the same schedule and show available updates and the upgrade command without downloading updates. Builds run from source never check for updates. See the [auto-update reference](../guide/reference/auto-update/) and the [environment variables reference](../guide/reference/environment/).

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
