---
title: "Closing the window shouldn't kill your coding agent: how BeagleTerm keeps terminals alive"
description: "BeagleTerm runs every terminal in a session server, the way tmux does. What that takes on Windows, WSL and SSH: a server-side screen, a split between ownership and lifetime, and handing PTYs to a new server during an upgrade."
target_keyword: "persistent terminal sessions"
venue: "dev.standardbeagle.com blog (canonical), cross-post to dev.to with canonical_url; submit to HN as a regular story, not Show HN"
status: DRAFT, not published
---

# Closing the window shouldn't kill your coding agent

If you run Claude Code for an hour on a refactor and your terminal window crashes, the agent goes with it. The usual fix is tmux. Start the agent inside a tmux session, detach, and reattach later. It works well on Linux and macOS, and it is what most guides for running Claude Code over SSH recommend.

BeagleTerm is a desktop terminal built on that same model. Every terminal, agent chat, desktop layout and command history belongs to a session server process. The window is a client that attaches and detaches. Kill the window process in the middle of a build, start the app again, and the build is still running, with its screen as it was. The same applies on a WSL distro or an SSH host, where BeagleTerm deploys its own session server the first time you connect.

This post covers three parts of making that work, and one bug that took a while to find.

## 1. Reattach paints the screen, not the history

The first version kept a ring buffer of output for each terminal and replayed it on reattach. That gets three things wrong:

- Replay cost grows with history.
- Once the ring evicts its head, the replay can start in the middle of an escape sequence.
- A full-screen program like htop or vim produces thousands of redraws, and only the last one matters.

So the session server now runs a terminal emulator of its own for every PTY. It is a vendored fork of XTerm.NET (MIT), fed from the same chunks as the output ring, under the same lock. When a window attaches, the server serializes the current screen and sends that. The ring is still there, as the live delivery path and as a fallback.

We measured the difference. Fifty redraw frames of a full-screen program reattach in 81 bytes. Two thousand lines of scrolling output reattach in 31 KB. Scrollback on the server is bounded at 500 lines by default (`BEAGLE_SCREEN_SCROLLBACK`).

Inline images come back too. A Sixel or iTerm2 image moves the cursor by its height in rows, so the window sends its cell size in CSS pixels, and the server's screen advances the cursor by the same amount the browser-side image addon does. It records which cells the image covers, and the snapshot re-emits the raw image sequence. Without that, everything after an image was painted several rows too high after a reload.

Nested full-screen programs come back as well. One demo runs an agent's full-screen UI, a shell on its own alternate screen inside it, and vim inside that shell. Reload the window and vim is there. Quit vim and the shell's output is there. Leave the shell and the agent's screen returns, although the agent never drew it again.

## 2. A disconnect releases a session; it never closes it

The second problem was agent chats. BeagleTerm runs Claude Code and ACP agents (GitHub Copilot CLI, Antigravity, opencode) as chats owned by the server. Each chat surface used to keep a map from session id to the client that opened it, and removing a client from the map also closed the agent. So a page reload killed a running agent, while the PTY sessions beside it survived by design.

The fix was to split two things that had been one field: who owns a session, and how long it lives. A client disconnect now detaches the session. Notifications go into a byte-capped buffer while nobody is attached. A `list` / `attach` pair brings the session back with its transcript replayed. Only sessions whose agent has exited age out, and even then the transcript is kept on disk, on the host that ran the agent.

The rule we use for any new per-connection resource is a question: when the client goes away, should this be released or destroyed? Agents, PTYs and PowerShell runspaces are released. File watchers and database connections are destroyed.

## 3. Upgrading the server without restarting the terminals

A session server that survives the window still has to be upgraded. The obvious way to do that ends every terminal it holds. On Linux, BeagleTerm now hands its terminals to the new server instead.

A terminal survives its server on Linux as long as some process keeps the PTY master open. The PTY child is spawned with `forkpty`, so it leads its own session and process group, and the server's exit does not signal it. What kills it is the last close of the master, which hangs up the line and sends `SIGHUP`.

So the old server starts the new one and passes it each PTY master, plus a pidfd for each child, over a Unix socket with `SCM_RIGHTS`. With them it sends the serialized screen, the geometry, the process id and the per-process token that the `beaglectl` CLI uses to prove which terminal it runs in. The old server keeps its own copies of the descriptors until the new one confirms it is serving. A failure before that point rolls back, and no terminal is lost.

We rejected `execve` in place. It keeps children as children, but after the exec there is nothing to roll back to, and a new build that fails to start would close every master. The demo for this shows a shell, htop and a counter on one desktop. The server is upgraded from the shell. The shell has the same process id afterwards, and htop and the counter never stop.

This is phase 1. macOS takes the old stop-and-restart path for now. On Windows the plan is a small PTY host process that owns the ConPTY sessions, because transferring a pseudoconsole handle depends on the private layout of one `conpty.dll`. herdr's `hc update` already keeps terminals alive through an upgrade, and we used it as the bar to meet.

## The bug: Ctrl+C did nothing in any remote terminal

For a while, Ctrl+C did nothing in a remote terminal when a program was running in the foreground. Everything we checked looked right. termios showed `isig` and `intr = ^C`. The shell had a controlling terminal, and its child was in the foreground process group. The `^C` byte reached the line discipline and was echoed.

The cause was in how the server was started. Over SSH and WSL, the server is launched as a background job, and a shell sets `SIGINT` and `SIGQUIT` to `SIG_IGN` for background jobs. An ignored disposition survives `exec`; a handler does not. So every PTY child, and every child of those, inherited an ignored `SIGINT`. Interactive bash re-enables `SIGINT` for itself, which is why Ctrl+C worked at an idle prompt and failed only against a foreground program. That looks like a signal delivery bug, and it is not one.

The server now writes `SIG_DFL` over the inherited ignores at startup, before .NET registers its own signal handlers. The quickest check on any daemon is `grep SigIgn /proc/<pid>/status`: bit 2 set means every terminal under that process has a dead Ctrl+C.

## Where it stands

BeagleTerm 1.2 runs on Windows 11 x64, with an installer that updates itself, and on Linux x64 from an archive. A macOS build is an unsigned preview that has not been tested on a Mac yet. Remote hosts must be Linux x64. The installer is not Authenticode-signed yet, so SmartScreen warns on first install. The limits page in the guide lists the rest.

The code is Apache-2.0 at github.com/standardbeagle/beagle-term. The design notes quoted here are in `docs/design/` and `AGENTS.md` in the repository.
