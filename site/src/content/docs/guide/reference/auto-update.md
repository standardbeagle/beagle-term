---
title: Auto-update
description: How BeagleTerm finds, verifies, and applies updates, and how a release is published.
---

## What the app does

A per-user install checks for updates 45 seconds after launch and every 6 hours after that. Nothing is applied automatically. When an update is ready, a status-bar button reads "Update to X" and then "Restart to update", and asks you to confirm twice.

Applying an update stops the local session server, which ends local sessions. Remote hosts follow through the usual redeploy: the new payload hash triggers a replace question on the next connect.

The portable copy updates in place the same way. Builds from source report updates as disabled.

## Verification

The app lists the recent releases of [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases), stable and beta, and reads the feed for its own channel, `releases.<channel>.json`, from each release that has one. It requires https, fetches each feed's `.sig` beside it, and verifies an ECDSA P-256 / SHA-256 detached signature against a public key pinned in the app. Velopack then checks each package against the SHA-256 in the signed feed.

## Not implemented

- Delta packages: each update downloads a full package of about 190 MB.
- Authenticode signing: SmartScreen warns on first install.
- Self-update on macOS and Linux.
- A persistent in-app channel preference. An install follows the channel it was installed from (`win`, or `beta-win` for a beta Setup.exe); `BEAGLE_UPDATE_CHANNEL=beta-win` switches a stable install to betas.

## Publishing a release

Tag a commit on `main` with `vX.Y.Z`. The release workflow publishes, packs with Velopack, signs the feed, and uploads to the releases repository. A tag such as `vX.Y.Z-beta.N` goes to the `beta-win` channel.
