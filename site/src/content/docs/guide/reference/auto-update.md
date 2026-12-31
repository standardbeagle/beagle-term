---
title: Auto-update
description: BeagleTerm checks for new releases automatically, verifies each signed feed, updates Windows and remote session servers, and notifies Linux and macOS installs.
---

BeagleTerm checks for new releases 45 seconds after launch and every 6 hours after that. Each check fetches only the release list and the feed (a small signed list of the release's packages) and verifies the signature before trusting it. The update package isn't downloaded until you ask.

## What the app does

Your terminals, coding-agent chats, desktop layout, and command history live in a background **session server** so they keep running when you close the window. Updating the app on your computer and upgrading a remote host's session server are separate steps.

### Updating on Windows

1. Click the build chip (the version label in the status bar) to open the update panel. The `≡` app menu also shows an **Update to X** row when a release is ready.
2. **Before you download:** In the current release, a downloaded update installs at the next start even if you skip **Restart to update**. Installing stops the local session server and restarts programs afterward, so let any script that shouldn't run twice finish first. Click **Download** to fetch the full package of about 250 MB.
3. Click **Restart to update**, then confirm **Restart now? Local sessions end** to install it right away.

Applying the update ends your local shells, builds, scripts, and coding agents; the old processes don't stay alive. While `BEAGLE_AUTO_RESTART` isn't `off`, BeagleTerm starts new ones after the restart:

- Plain shells reopen in the same folder.
- Coding-agent chats that can resume open again, and an agent that was working is told to continue. Chats that can't resume reopen read-only, with **Resume** or **Start over**.
- Builds, tests, and dev servers start again from the beginning when BeagleTerm knows their starting folder, except commands that publish or push.

To turn that off, run `setx BEAGLE_AUTO_RESTART off` and start BeagleTerm again.

In the next beta, a downloaded update waits for your click, and updates normally keep the local session server running. BeagleTerm asks to confirm only when local programs would end, and ended builds, tests, or dev servers offer **Run again** instead of starting by themselves.

### Updating on Linux and macOS

Linux and macOS installs don't update themselves yet, so BeagleTerm checks on the same schedule and notifies you instead. When a release is ready, choose **Copy the upgrade command**, then paste and run it in a terminal (or re-run the command in [Install](../../install/)).

### Remote hosts

Each remote host runs its own session server (see [Remoting](../../features/remoting/)). The next time you connect to a host whose build differs from your app's, BeagleTerm checks what a live upgrade (replacing the running session server in place) would interrupt.

- If nothing would be interrupted, BeagleTerm normally upgrades the host without asking, and it can wait for an active coding agent to finish its current turn first.
- It asks first if it can't tell what would be interrupted, if work would be interrupted, or if the host refuses a live upgrade. It also asks if you set `BEAGLE_UPGRADE_ASK=always`. Run `setx BEAGLE_UPGRADE_ASK always` on Windows, or export it in the shell that starts BeagleTerm elsewhere, then start BeagleTerm again.

## Verification

BeagleTerm lists recent stable and beta releases in [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases). For each release that has a feed for its channel (stable or beta), it fetches `releases.<channel>.json` and the `.sig` file beside it over HTTPS. It verifies the feed's detached ECDSA P-256 / SHA-256 signature against a public key pinned in the app. Each entry in that signed feed lists its package and SHA-256 hash.

## If no update appears

Open the update panel from the build chip to check your version, or click **Check now** to look right away. A beta install follows the `beta-win` channel, and there's no stable release yet. Look at the latest beta in [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases) for a `releases.beta-win.json` feed and its `.sig` file, or see [Troubleshooting](../../troubleshooting/).

## Not implemented

- **Delta packages:** Every Windows update downloads the full package.
- **Authenticode signing:** The Windows installer isn't signed yet, so Windows SmartScreen can warn on first install.
- **A persistent in-app channel preference:** An install stays on the channel it came from: `beta-win` for a beta `Setup.exe`, or `win` for a stable release. Once a stable release ships, run `setx BEAGLE_UPDATE_CHANNEL beta-win` and start BeagleTerm again to switch a stable install to betas.

## Publishing a release

Only people who work on BeagleTerm publish releases; you don't need this to update the app. Tag a commit on `main` with `vX.Y.Z` (the release workflow refuses tags that aren't on `main`), or use a tag such as `vX.Y.Z-beta.N` to target the `beta-win` channel. The release workflow builds the app, packs it with Velopack, signs the feed, and uploads to [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases); the release waits for a reviewer's approval. Builds from source report updates as disabled.
