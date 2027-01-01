---
title: Phone access
description: Watch live BeagleTerm terminals and reply to coding agents from your phone over Tailscale with the optional web host.
---

Say you started `npm run build` in one terminal at your desk and a coding agent in another, then stepped away. Because BeagleTerm's background **session server** owns your terminals instead of the window (see [Persistence](../../features/persistence/)), you can watch the build and answer the agent from your phone over Tailscale.

![Build and coding assistant on a phone; tapping answers the assistant's question, and the answer appears at the desk](film:phone-terminals)

Phone access uses an optional **web host** (`beagle-web`) that ships with BeagleTerm for Windows, Linux, and macOS. The desktop app never needs it, and it stays off until you start it. Tailscale publishes it over HTTPS, so only devices on your tailnet (your own private Tailscale network) can reach it. Because it listens on `127.0.0.1`, other programs on that computer can reach it as well. Your computer also has to stay awake while you use it.

## Set it up

Install and sign in to [Tailscale](https://tailscale.com/download) on both devices, turn on HTTPS for your tailnet, and keep a BeagleTerm window open so you can approve pairing. On Linux, you may need `sudo tailscale set --operator=$USER` to publish without root.

1. Since Tailscale has to be connected before BeagleTerm can publish, open **Settings → Remote access** and check the **Tailscale**, **Web host**, and **On your tailnet** status rows (**Check again** refreshes them); a connected **Tailscale** row shows **Connected as \<name\>**.
2. Because the web host stays off by default, press **Start the web host**. Once started, **Web host** shows **Running on \<address\>**.
3. Once **Tailscale** shows **Connected as \<name\>** and **Web host** shows **Running on \<address\>**, press **Publish on my tailnet** so your phone can reach it over HTTPS; afterwards, **On your tailnet** shows **Published at \<address\>**.
4. Under **Pair a device**, press **Show a pairing code** and scan the QR code, or open the link under **No camera? Open this on the device:**. Each code works once for five minutes.
5. Compare the eight-character code in **Allow “\<device\>” to use BeagleTerm?** on your computer with the one on your phone, and press **Allow** only if they match. Leave **Full terminal** and **Approve** off for now; neither permission is needed for this, and you can turn both on later. If nobody answers in two minutes, it's declined.

You pair once. A sign-in lasts 12 hours and renews by itself. To pair a web host running on another connected computer, use **Web hosts on your other computers** on the same page.

## First look on your phone

Your phone opens on **Inbox** (beta), with **Terminals**, **Chats**, **Projects** (beta), and **Settings** in the bottom bar. Tap **Terminals**, then tap the terminal where the build runs to see the same live screen you left at your desk. It's read-only on a new phone, because plain shells stay locked until you turn on **Full terminal** for that device.

Tap the back button (`‹`) and open your coding agent. Agent terminals accept replies by default with no extra permission, so type your answer in **Message the agent** and press **Send**. Because the agent's terminal is still open at your desk, the first reply asks “Type here anyway?” Tap **Type anyway**, and it won't ask again for that terminal until your next sign-in. Your desk keeps the terminal and shows what you type.

## Working in a terminal on your phone

Opening a terminal streams the session server's visible screen with colors intact, without attaching to or resizing your desktop. There's no scrollback on the phone. Dragging moves the view, or scrolls when the program in the terminal handles the mouse or fills the screen.

- **View:** **Wrap** (the default) folds long lines to fit the phone, while **Grid** keeps the terminal's own columns. Full-screen programs always use **Grid**. Zoom with **A−**, **A+**, or pinch.
- **Input:** Tap quick-answer buttons when prompted, use **Message the agent** or **Type a command** with **Send**, or tap the key bar (`Esc`, `^C`, arrows, `Ctrl`, and `/` for agent slash commands).

When the session server pauses or blocks phone typing, it tells you why:

- *“Read-only.”* — It's a plain shell. Turn on **Full terminal** for this phone in **Settings → Remote access** on your computer to unlock it.
- *“Someone has an unsent line in this terminal at your computer. It was left alone.”* — Send or clear that line at your desk first.
- *“It is asking for a password or secret. Answer that at your computer.”* — A password a terminal program asks for (`sudo`, `ssh`) is only answered at the computer. A prompt from BeagleTerm's own console can be answered with **Full terminal**, and a secret one also needs Face ID or fingerprint.

## Terminals on SSH and WSL hosts

**Terminals** groups local sessions under **Your computer** and remote SSH or WSL sessions under their host name (see [Remoting](../../features/remoting/)). For remote hosts, the web host is attach-only. It never deploys or starts a session server there, and it never asks for SSH credentials.

## Permissions

A new phone can watch any reachable terminal, answer coding-agent questions, and type into agent terminals (`claude`, `codex`, `gemini`, `aider`, and other known agents). On Windows, an agent is recognized only if it runs as its own `.exe`, not as a script run by Node or Python. Files stay off-limits until you grant more permissions.

| Permission | What it adds |
| --- | --- |
| **Full terminal** | Type into plain shells, use **New terminal here** or **Run a command**, answer BeagleTerm's own console prompts (Face ID or fingerprint for secrets), start or stop optional add-ons and services (extra components BeagleTerm runs), and use **Pages from this computer** to open a web page served on the computer's localhost, such as a dev server. |
| **Start agents** | Queue, reorder, hold, or start `claude` and `agy` (the Antigravity command line) in a project backlog (beta), and start or stop optional add-ons and services. |
| **Transfer files** | Browse, attach, view, or download files from a terminal's host (saving edits needs **Full terminal**). |
| **Agent chats** | Read and reply in `/acp` chats (BeagleTerm's own chat view for coding agents), press **Stop**, and answer permission requests (starting or resuming needs **Start agents**). |
| **Approve** | Answer this computer's “allow another client” cards with Face ID or fingerprint (remote hosts ask there), and tap **Turn on agent chats** in **Chats**. |

All five are off at first; you turn them on under **Paired devices** in **Settings → Remote access** (**Full terminal** and **Approve** are also on the pairing card). Your phone picks up a change when you next open a terminal, and turning **Approve** off leaves **Agent chats** on.

A phone can never read secrets or SSH credentials, change desktop layouts, shut down a desktop, or replace a session server. It can't change BeagleTerm's settings either, except its own **Agent chats** and permitted add-ons or services.

Press **Revoke** beside a device under **Paired devices** to cut off access at once. Each web host holds up to 20 devices and revokes any unused for 90 days.

## Notifications and Home Screen

The phone UI is a standalone web app. On iPhone, tap **Share › Add to Home Screen** first, because iOS requires it for push notifications.

Turn on **Notifications** in the phone's **Settings** drawer to get alerted when an agent needs you. Check delivery with **Send a test notification** under **Paired devices** on your computer. Notifications travel through your browser vendor's push service outside your tailnet, and they include the terminal name only if you opt in.

## From the command line

If you used Settings, you don't need this: it passes `--allow-host` for you.

```bash
bctl web start [--port N] [--allow-host <name:port>]... [--at-login]
bctl web status [--json]
bctl web stop
bctl web autostart off|status [--json]
```

Plain `bctl web start` accepts loopback (`127.0.0.1:5290`) only, so Tailscale phones are refused unless you pass `--allow-host <your-machine>.ts.net:8443` and run `tailscale serve --bg --https=8443 http://127.0.0.1:5290`.

**Warning:** Behind another reverse proxy, `--allow-host` means anyone that proxy lets in can reach the sign-in page, not only your tailnet.

Pass `--at-login` to start it at login (`bctl web autostart status` or `off`). Set `BEAGLE_WEB` to override where `bctl` finds `beagle-web`.

## When it doesn't connect

- **Publish on my tailnet fails.** Turn on HTTPS for your tailnet in Tailscale's admin page, and on Linux run the operator command above.
- **The pairing code is refused.** It's older than five minutes or already used, so show a new one.
- **The page won't load.** Check that your computer is awake, Tailscale is connected on both devices, and `bctl web status` prints `running`.
- **A remote host shows `· offline`.** The phone names the reason (not running, sign-in needed, older BeagleTerm, needs setup, or can't be reached). Open BeagleTerm on your computer and connect to that host there; it asks for what's missing (sign-in, setup, or an update).
- **A paired phone is rejected.** If it was revoked or unused for 90 days, pair it again from **Settings → Remote access**.
- **The screen drops briefly.** Your phone reconnects and refreshes automatically. Keys that didn't get through are shown in a line of their own, and you choose to send or discard them.
