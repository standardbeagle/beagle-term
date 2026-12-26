---
title: Phone access
description: Answer your agents from a phone with the optional web host, over your tailnet.
---

After this page you can pair a phone with BeagleTerm and decide what it is allowed to do.

The web host (`beagle-web`) is an optional add-on. It ships beside `BeagleTerm.exe` in both the installer and the portable zip, does nothing until you start it, and the desktop app never needs it.

## What a phone can do

A paired device sees the inbox: what your agents need, their questions and approvals, messages to review, and the terminals they run in. By default it can answer agent questions, watch terminals, and type into agents' terminals. It cannot read files without Transfer files, and it can never change settings. Each device has extra permissions, off until you turn them on:

| Permission | What it adds |
| --- | --- |
| Full terminal | Typing into plain shells too, not only agents' terminals. |
| Start agents | Starting or queueing `claude` or `agy` in a project, through that host's backlog. |
| Transfer files | Attaching files to a terminal's computer, and viewing and saving files from it. |
| Agent chats | Reading the `/acp` chats and taking part: prompts, Stop, answers to permission requests. |
| Approve | Answering "allow another client" cards, with Face ID or a fingerprint each time. The phone can also turn on Agent chats for itself, with Face ID once. |

You turn them on in **Settings → Remote access**. Agent chats can also be turned on from the phone's **Chats** tab when the phone has Approve. Turning Approve off does not turn Agent chats off.

## Set it up

You need [Tailscale](https://tailscale.com/download) signed in on the computer and on the phone. Only devices on your tailnet can reach the web host.

1. Open **Settings → Remote access**. It shows whether Tailscale is connected and whether the web host runs.
2. Press **Start the web host**.
3. Press **Publish on my tailnet**. This runs `tailscale serve --bg --https=8443`.
4. Under **Pair a device**, press **Show a pairing code** and scan the QR code with the phone's camera. The code works once, for a few minutes.
5. Allow the device on the computer when it asks.

**Paired devices** lists each device, when it was last seen, and its permissions. **Revoke** cuts a device off at once.

A web host on another computer, such as a server you reach over SSH, is paired from the same page, under **Web hosts on your other computers**.

## From the command line

```
bctl web start [--port N] [--allow-host <name:port>]... [--at-login]
bctl web status [--json]
bctl web stop
bctl web autostart off|status
```

`--at-login` starts the web host when you log in. `bctl` looks for `beagle-web` beside itself; set `BEAGLE_WEB` to its path if it lives elsewhere.
