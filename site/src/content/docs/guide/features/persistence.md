---
title: Persistence
description: Sessions, chats, layout, and history live on a session server, so closing the window ends nothing.
---

After this page you know what survives closing the window, what survives a daemon restart, and what does not.

## The model

BeagleTerm follows the tmux model. A session server (the daemon) owns PTY sessions, agent chats, desktop layout, and execution history. The window is a client that attaches and detaches. When a client disconnects, the server releases its sessions and does not close them.

## Closing a tab versus shutting a desktop down

Ctrl+W on a tab detaches the desktop. Its processes, attachments, and layout stay, and it appears in the sidebar's "Closed here" section. Reattach it from there and it comes back whole.

Shutting a desktop down is a separate action. It stops the recorded work first and then forgets the layout. If a stop fails or cannot be verified, the desktop is kept.

## What a reattach shows

The server runs its own terminal emulator for every PTY. On attach, it paints the current screen instead of replaying the byte history. In the project's measurements, 50 redraw frames reattach in 81 bytes and 2,000 lines of scrolling output in 31 KB. Scrollback after a reattach is 500 lines by default (`BEAGLE_SCREEN_SCROLLBACK`).

Layout state also covers agent chats, git panels, and open editors. An editor's unsaved draft is stored with its attachment, so a reload hands it back.

## When the daemon restarts

A daemon restart ends its processes. What remains is the record:

- Console history, agent chat transcripts, and `/claude` output are written to disk on the host that owns the session.
- On restore, a chat reopens read-only with its conversation replayed and a Resume button. Resume continues the provider's conversation where the provider supports it (Claude Code, and ACP agents that advertise `loadSession`) and starts fresh otherwise.
- A session that cannot be verified is never deleted. It shows as an interruption with Retry and Dismiss buttons.
- A GitHub Copilot chat from a BeagleTerm version that ran the Copilot SDK (`/pilot`) reopens read-only over its transcript, with **Start an ACP chat** to continue in `/acp copilot`.

Transcripts are never deleted by age or size. Past 8 MB a file's older lines move to an archive beside it. See [Environment variables](../../reference/environment/).

## What does not persist

- A running process does not survive a daemon restart. The in-app update restart also stops the local daemon.
- Port forwards belong to the window and end when it closes. See [Port forwarding](../../features/port-forwarding/).
- Built-in git panels (`gitStatus`, `gitBisect`, `gitConflict`, `gitDag`, `gitHistory`, and `gitBlame` when it names a file) persist, and they re-fetch their contents on restore.
- A raw `ssh://` or `docker://` session has no session server, so none of this applies to it.
