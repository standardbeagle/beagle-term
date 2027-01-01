# Announcement drafts (DRAFTS ONLY: nothing here is posted or submitted)

Swap in the stable asset links (`releases/latest/download/...`) before posting.

---

## Show HN

**Title (HN allows 80 characters; this is 71):**

> Show HN: BeagleTerm – a terminal whose coding agents outlive the window

Alternates:
- Show HN: BeagleTerm – tmux-style sessions for Windows, WSL and SSH, with a GUI (78)
- Show HN: BeagleTerm – keep Claude Code running after you close the terminal (75)

**URL:** https://github.com/standardbeagle/beagle-term

**First comment (posted by the maker, immediately):**

> [Maker: adjust the voice to your own.] Hi HN. I build BeagleTerm at Standard Beagle, a small UX agency that also makes developer tools.
>
> The problem I started with: on Windows, closing or crashing the terminal took my shells and my coding agents with it. On Linux the answer is tmux, and if you already live in tmux you may not need this. I wanted the same model in a desktop app, including for the WSL distros and SSH boxes I work on.
>
> How it works: every terminal, agent chat, layout and history belongs to a session server process, and the window attaches to it. `/wsl` or `/workspace user@host` uploads and starts that server on the host the first time you connect (a self-contained build if the host has no .NET 10), so the remote side needs nothing installed. Reattaching paints the screen from a terminal emulator running in the server, so htop, vim and Sixel images come back as they were, not replayed from a log.
>
> The agent part grew out of running several Claude Code sessions at once and missing the one waiting on a permission prompt. Each terminal reports one of five states (disconnected, needs input, stalled, working, ready). An agent with the bundled plugin (skills + an MCP server) can ask you a decision as an option card, post "needs you", or put a table or a plan beside its terminal. An optional web host shows the same Inbox on your phone over your Tailscale tailnet. Answering anywhere clears it everywhere. The plugin installs for Claude Code, Codex, Gemini, opencode and Copilot.
>
> What it does not do yet, so nobody has to find out the hard way:
> - The client is Windows 11 x64 or Linux x64. macOS builds exist but are an untested preview.
> - Remote hosts must be Linux x64.
> - [IF STILL TRUE] The Windows installer isn't Authenticode-signed yet, so SmartScreen warns. The update feed is signed, and there is a portable zip and a source build.
> - Live upgrade of the session server without restarting terminals works on Linux only. On Windows an upgrade restarts the local server, and a running process does not survive that.
>
> Prior art I learned from: tmux, obviously, and herdr's `hc update`, which kept terminals alive through an upgrade before we did. Apache-2.0. The demo videos use scripted stand-in agents so they are repeatable, and the narration says so.
>
> I'll be here all day. I'd most like to hear what breaks on your machine.

---

## Reddit: r/ClaudeAI (Jan 13; check the live sidebar rules and flair first)

**Title:** I built an open-source terminal where Claude Code keeps running after you close the window, and its permission prompts reach your phone

**Body:**

> I run several Claude Code sessions at once, mostly in WSL and on a Linux box over SSH, and kept losing them to a closed terminal or missing the one stuck on a permission prompt. So we built BeagleTerm (Apache-2.0, Windows and Linux).
>
> What it does for Claude Code specifically:
> - Sessions live in a session server, the tmux model. Close the window and `claude` keeps running. `/wsl` and `/workspace user@host` deploy that server to the host for you.
> - Each terminal shows working / needs input / stalled / ready. A permission prompt lights the tab and raises a system notification if you're elsewhere.
> - Inside a BeagleTerm terminal Claude Code loads a plugin (skills + MCP) for that session only, writing no config. With it Claude can ask you a decision as an option card with its recommendation, post "done" / "needs you", or open its dev server in a browser panel.
> - Optional phone client over your Tailscale tailnet, paired with a one-time QR code. Answer on the phone and it clears on the desktop.
> - Agent teams work because BeagleTerm terminals answer tmux commands (split-window, send-keys, capture-pane...), so each teammate opens as a tile.
>
> Compared with Remote Control: Anthropic's Remote Control is simpler if you run one session and use the Claude app. This is for several agents (not only Claude), across several hosts, on your own machines.
>
> Limits: macOS is an untested preview, remote hosts must be Linux x64, [IF STILL TRUE] the Windows installer isn't code-signed yet.
>
> AI involvement: most commits are co-authored with Claude Code, and every change goes through the project's test suite. The demo video uses scripted stand-in agents so it is repeatable.
>
> Repo: github.com/standardbeagle/beagle-term. Happy to answer questions here.

[attach: agent-fleet mp4, ~50 s]

---

## Reddit: r/commandline (Jan 14, text post, one clip)

**Title:** BeagleTerm: a GUI terminal built on the tmux model, with a server-side terminal emulator so reattach paints the screen instead of replaying output

> Body: a 4-paragraph version of the engineering article (server-side screen: 50 redraw frames reattach in 81 bytes, 2000 scrolling lines in 31 KB; ownership vs lifetime; SCM_RIGHTS live upgrade on Linux; the SIG_IGN Ctrl+C bug), the limits list, and the repo link. Credit tmux and herdr. No marketing adjectives.

## Reddit: r/selfhosted (Jan 6, the week before Show HN; ONLY in the weekly New Project Megathread)

> Project: BeagleTerm, a desktop terminal whose sessions run on your own machines (local, WSL, SSH), with an optional phone web host (`beagle-web`) reachable only on your Tailscale tailnet. No BeagleTerm account or cloud service.
> Repo / license: github.com/standardbeagle/beagle-term, Apache-2.0
> AI involvement: most commits are co-authored with Claude Code; every change goes through the project's test suite. (The megathread requires this field.)

## Reddit: r/PowerShell (Jan 19, with article 7)

**Title:** A terminal where PowerShell output stays objects: sortable grids, ticked rows become $sel, a per-stage pipeline X-ray

> Lead with the tick-and-pipe clip. Body: `ls -la | Select-Object -First 5` runs as bash through PsBash and keeps its objects; grids filter and sort, ticked rows become `$sel`; Pipeline X-ray; any command as a form. Limits + repo link.

---

## X / Bluesky thread (Jan 12, a few hours after Show HN; native video upload)

1/ BeagleTerm is now public and open source (Apache-2.0). It's a desktop terminal whose shells and coding agents keep running after you close the window. Windows and Linux, plus WSL and SSH hosts. [session-survival clip]

2/ It works like tmux. A session server owns every terminal, and the window attaches to it. Kill the app mid-build, reopen it, and the build and htop are still there, screen intact.

3/ `/wsl` or `/workspace user@host` deploys that server to the host on first connect. Nothing to install there first.

4/ Running several agents? Every terminal shows working / needs input / stalled / ready. The one waiting on a permission prompt lights its tab. [agent-fleet clip]

5/ Agents with the bundled plugin can ask you a decision as an option card, post "needs you", or show a table beside their terminal. Claude Code, Codex, Gemini, opencode, Copilot.

6/ Optional: answer them from your phone over your own Tailscale tailnet. Answer once, and it clears everywhere. [phone clip]

7/ Limits: macOS is an untested preview, remote hosts must be Linux x64, [IF STILL TRUE] the Windows installer isn't code-signed yet. Repo + install: github.com/standardbeagle/beagle-term

(Bluesky: same text; posts 2 and 5 fit 300 chars as written.)

---

## LinkedIn (Standard Beagle page + founder repost, Jan 12)

> We've open-sourced BeagleTerm, the terminal our team uses to run coding agents all day.
>
> We're a UX agency, and the problem we kept seeing was a UX problem, not a model problem. Agents wait on people. A permission prompt sits in a tab nobody is looking at, and an hour goes by. So BeagleTerm gives every agent the same small set of states, and routes each "needs you" to one Inbox, on the desktop or on your phone. Answering in one place clears it everywhere.
>
> Underneath is a session server, the same idea as tmux. Your shells, builds and agents keep running after you close the window, on your machine, in WSL, or on an SSH host.
>
> It's free and Apache-2.0, for Windows and Linux. macOS is a preview. Link in the comments.
>
> #DeveloperTools #AIagents #OpenSource

---

## Product Hunt (only after code signing + winget land)

- **Name:** BeagleTerm
- **Tagline (≤ 60 chars):** The terminal where your coding agents outlive the window (56)
- **Description (≤ 260 chars, this is 240):** A desktop terminal whose shells and AI coding agents keep running after you close it, on your machine, WSL or SSH hosts. Every agent's questions land in one Inbox, on desktop or phone. Claude Code, Codex, Gemini, Copilot. Free, open source.
- **Topics:** Developer Tools, Open Source, Artificial Intelligence, Terminal
- **Gallery:** session-survival poster, agent-fleet, phone-terminals, talk, tick-and-pipe posters; the 45 s survival cut as the video.
- **Maker comment:** shortened Show HN first comment; same limits list.
- **Do not:** ask for upvotes anywhere, use "launching today, support us" DMs, or schedule while SmartScreen still warns.
