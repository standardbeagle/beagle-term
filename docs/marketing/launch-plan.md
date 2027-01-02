# BeagleTerm launch and SEO plan

Status: draft, 2026-12-12. Working copy: the Claude Doc this was exported from. Nothing here has been posted or submitted.

Files in this folder:

- `launch-plan.md`: this plan.
- `drafts/article-keep-claude-code-running.md`: article 1, the how-to.
- `drafts/article-architecture-session-server.md`: article 2, the engineering deep dive.
- `drafts/article-agent-inbox-phone.md`: article 3, the agent inbox and phone.
- `drafts/announcements.md`: Show HN, Reddit, X/Bluesky, LinkedIn, Product Hunt.

The README video plan below maps every video in the demo-video harness (PRs #109 and #115) to where it is used, and gives shot lists for the two new ones.

## Summary

BeagleTerm's strongest claim is one most people can check in ten seconds: close the window and the shells, builds and coding agents keep running, on Windows, in WSL and over SSH. The plan leads with that, makes the agent inbox the second beat, and gives PowerShell users their own channel. It ships v1.2.0 stable quietly, fixes the guide pages that contradict the README, uses the holiday weeks to publish articles and comparison pages, and spends the one Show HN on Tuesday 2027-01-12. Every draft names its limits up front and credits tmux and herdr.

### Top 10 recommendations

1. **Fix the stale guide pages first.** The index, compare overview and limitations pages contradict the README on platforms, Sixel and table sorting. A Show HN reader who finds that will stop trusting the rest. Effort: half a day.
2. **Post Show HN on Tue 2027-01-12, not with stable.** Ship stable quietly the week of Dec 15 and keep Dec 19 to Jan 4 free of launch posts. Effort: none; it is a scheduling choice.
3. **Lead with persistence; the agent inbox comes second.** One line: "The terminal where your shells and coding agents keep running after you close it." Effort: README, repo description and topics, about an hour.
4. **Replace the README hero with one continuous survival take.** 15-18 s, silent, captioned, cut from the existing `survival/` segments in the #109 harness. The agent half goes in clip 2 (`asks-with-buttons`). Effort: 1 day.
5. **Record one unscripted clip: remote in one command.** `/workspace user@host` deploys, close, reopen, still running. It is the only end-to-end proof with no scripted agent. Effort: 1 day in the container stack.
6. **Publish the top three articles on our own site as the canonical copy.** The Claude Code how-to goes up before Show HN so it can be indexed; the inbox and phone piece goes up in launch week for r/ClaudeAI; the architecture deep dive follows a week later as a regular HN story. Drafts are written. Effort: 1-2 days to edit and publish.
7. **Publish dated, honest comparison pages.** Warp, tmux/Zellij, Windows Terminal, Wave, Claude Code Remote Control, each with "choose X instead if...". Re-verify Warp monthly. Effort: 2-3 days.
8. **Gate the launch on clean-machine installs by 3-5 people.** Ask them for feedback and bug reports, never votes. Effort: a few hours of coordination.
9. **Make recovery the first metric.** Count evaluators who report a successful close-and-reopen, and run a standing Discussion: "What did you expect to survive that didn't?" Stars come second. Effort: set up once.
10. **Hold Product Hunt until signing and winget land.** Submit only to active awesome-lists that accept the project today; `awesome-claude-code` needs 100 stars and a human-filed form. Effort: low, later.

The calendar puts all ten in order with dates; decisions for you are at the end.

## Positioning

Lead with persistence, close with the agent Inbox. All five council members put persistence first, because it can be shown in 20 seconds and it maps to the searches with the clearest intent.

**One-line pitch (14 words):** The terminal where coding agents keep running, and ask you when they need you.

**Elevator version:** BeagleTerm is an open-source desktop terminal whose sessions live in a session server, so builds, shells and agent chats keep running after you close the window, on Windows, in WSL and on SSH hosts. Agents running in it ask you questions as cards, post "needs you" to one Inbox, and reach you on your phone.

**The two differentiators, in this order:**

1. **tmux-style persistence with a GUI, including on Windows, with nothing to install on the remote host.** `/wsl` and `/workspace user@host` deploy the session server themselves. Reattach paints the current screen from a server-side emulator, so htop, vim and Sixel images come back as they were.
2. **Agents ask, you answer in place, from any client.** Option cards, interviews, plan approval, one Inbox, and a phone client over your own tailnet. An answer on any client clears the item on all of them. This answers the recurring HN complaint that terminal-only agent harnesses show too little.

The PowerShell object grids are a second acquisition channel with their own audience. They stay out of the headline. Fleet, project view and Strata are documentation material, not launch material.

**Where competitors are stronger (the site and launch posts say this first):**

| Competitor | Where it wins today |
| --- | --- |
| tmux, Zellij 0.44 | Twenty years of trust, run everywhere including macOS and ARM hosts. Zellij added Windows and a browser client in 2026. |
| Warp | Funding, polish, weekly releases, Oz cloud orchestration, an open-source ADE. |
| Claude Code desktop and Remote Control | First-party, a git worktree per session, phone hand-off without Tailscale (paid plan, one remote session per instance). |
| Conductor, Claude Squad | Worktree and PR review flow. Conductor is Mac-only, which is the Windows opening. |
| herdr | Got to live daemon upgrade (`hc update`) first. The design doc already credits it. |
| Ghostty, Windows Terminal, iTerm2 | Mature rendering, signed, in every package manager. |

**Audiences, ranked:** (1) Windows and WSL developers running Claude Code or other agent CLIs; (2) developers running several agents in parallel; (3) developers with agents on a remote Linux box over SSH; (4) PowerShell power users. macOS-first developers wait until a Mac build has been tested.

## README video plan

The README gets one silent autoplaying hero loop and four click-to-play clips. Every other video goes to a gallery page and a YouTube playlist. All five members chose an animated WebP for the hero, because GitHub autoplays it, while an uploaded mp4 renders inline but needs a click and starts muted.

**Formats**

- **Hero:** animated WebP, 15 to 18 s, silent, burned-in captions, under about 5 MB (check after compression and on GitHub mobile). It links to the full narrated mp4.
- **Feature clips:** mp4 uploaded through the GitHub web editor (stored as user-attachments, not in git), each under 60 s, with its poster WebP. The harness produces the poster for each video, and a README WebP for one that asks for it (`"animation": true` in its `demo.json`): only the hero needs it.
- **Disclosure:** the line "agents in these demos are scripted stand-ins" goes into the on-screen captions and into the README text, not only into the narration, because README video plays muted.

**README order:** hero text, status line, hero loop, Quick start (in flight), then "See it work" with the four clips, then limits.

### What each video is for

| Video | Harness dir (PR) | Placement | Target cut | Shows |
| --- | --- | --- | --- | --- |
| **hero-proof** (new) | new `hero/` `a silent cut of the survival``/` segments (#109) | README hero loop | 15-18 s | Kill the window mid-build, reopen with build and htop intact, detach a desktop and bring it back. One continuous take, no splice |
| session-survival | `survival/` (#109) | README clip 1 | 40-45 s | Kill the app process, reopen, build and htop repainted; detach and reattach a desktop |
| asks-with-buttons | `asks-with-buttons/` (#1802, replaces `talk/`) | README clip 2 | 93 s | Questions buried in a report become cards: an option card with a recommendation, two details, plan approval |
| phone-terminals | `phone-terminals/` | README clip 3 | 70 s | A build and an assistant on the phone, a question answered with a tap, the answer at the desk |
| tick-and-pipe | `tick-and-pipe/` | README clip 4, inside a collapsed "PowerShell" block | 69 s | Filter a grid, tick rows into `$sel`, Pipe to |
| **remote-in-one-command** (new) | new `remote/` | Feature page, YouTube, Show HN comment | 40-50 s | `/workspace` to a fresh container host, server deploys itself, a real (unscripted) `claude` starts, window closed and reopened, port offered in the Ports drawer |
| agent-fleet | `fleet/` (#109) | Agents feature page, r/ClaudeAI post | 50 s | Four agent cards with one set of states, attention follows you, server restart mid-work |
| server-upgraded | `server-upgraded/` | Persistence page, engineering article, r/commandline | 66 s | Upgrade the server; the shell keeps its pid, htop and a counter never stop. Labelled "Linux" |
| project-view | `project/` (#109) | Projects feature page | 40 s | Agent work and wait time, test history, prompts linked to files and runs |
| tour | `tour/` (#109) | YouTube overview, Product Hunt gallery | 60 s | Objects, htop inline, Sixel surviving reload, bctl driving the window |
| pipeline-lost-rows | `pipeline-lost-rows/` | Live output page, r/PowerShell | 62 s | X-ray shows which pipeline stage dropped which rows |
| output-you-can-click, command-as-a-form, git-status-you-can-work-in, test-failed-click-it, open-a-database, table-from-any-script, pictures-in-the-terminal | `<name>/` | Live output page, r/PowerShell, YouTube | 55-73 s each | As titled |
| your-own-look | `your-own-look/` | Styling your output page, r/PowerShell | 71 s | A stylesheet for your own objects |
| windows-extras | `powershell/windows-extras/` (#115) | YouTube | 30-40 s | Files on an SSH host beside the local machine |
| latest, latest-tail | `latest*/` (#109) | Release notes and changelog only | as is | UI changes in this release |
| **install-quickstart** (new, after one-line installers land) | new `install/` | Download page, YouTube | 60 s | One-line install on a clean Windows VM, SmartScreen shown honestly if still unsigned, first session |

### Shot lists for the new videos

**hero-proof (15-18 s, silent loop, captions only, one continuous take)**

1. 0-3 s. A build scrolls in one tile, htop runs in another. Caption: "A build and htop are running."
2. 3-6 s. The app process is killed; the screen goes to desktop. Caption: "Kill the window."
3. 6-10 s. The app reopens and both tiles repaint mid-build. Caption: "Reopen. Nothing stopped."
4. 10-14 s. Ctrl+W on the second desktop; it moves to the Detached list, still running. Caption: "Close a tab. It keeps running."
5. 14-18 s. Reattach it; htop is where it was. Caption: "Your terminal, kept. Windows, Linux, WSL, SSH."

The agent half of the pitch is README clip 2 (`asks-with-buttons`), placed directly under the Quick start. The council rejected a hero stitched from several videos: at 15 s it is unreadable, and a splice can read as one real session that never happened.

**remote-in-one-command (40-50 s, narrated)**

1. Title card: "Claude Code on a remote box, from Windows."
2. Type `/workspace demo@devbox`. Show the first-connect deploy message.
3. The prompt appears. Type `claude` and give it a real prompt that starts a dev server.
4. The Ports drawer offers the new port; press Forward. Open it in the browser panel.
5. Close the window. Reopen. The agent is still working, with its screen as it was.
6. Outro card with the limits: "Remote hosts: Linux x64."

Record it in the harness's container stack (hostname `devbox`, user `demo`) so no real host or user name appears. It is the only clip with a real model, which answers the "the demos are scripted" objection.

## Article backlog

Three articles carry the launch, one per differentiator and one per search cluster. Each of them was on all five members' lists. Full drafts of the top three are in the PR under `docs/marketing/drafts/`. Canonical copies go on dev.standardbeagle.com; dev.to and Medium get cross-posts with `canonical_url`.

| # | Title | Angle | Target keyword | Venue | When |
| --- | --- | --- | --- | --- | --- |
| 1 ★ | Keep Claude Code running after you close the terminal (Windows, WSL and SSH) | How-to: tmux first, then BeagleTerm, limits of each. Useful without installing anything | keep claude code running after closing terminal | Own site (use-case page), dev.to | Before Show HN (indexing) |
| 2 ★ | Closing the window shouldn't kill your coding agent: how BeagleTerm keeps terminals alive | Engineering: server-side screen (50 redraws reattach in 81 bytes), ownership vs lifetime, `SCM_RIGHTS` live upgrade, the `SIG_IGN` Ctrl+C bug | persistent terminal sessions | Own blog, then HN as a regular story, Lobsters | 1-2 weeks after Show HN |
| 3 ★ | One inbox for every coding agent, on your desk and on your phone | UX-agency view: five states, questions as cards, answer once and it clears everywhere, phone over a tailnet; fair comparison with Remote Control | claude code on phone, manage multiple coding agents | Own blog, dev.to, LinkedIn article | Launch week |
| 4 | tmux for Windows in 2026: what actually works | Survey: tmux in WSL, Zellij 0.44 on Windows, BeagleTerm; when to pick each | tmux for windows | Own site, dev.to | Before Show HN |
| 5 | Claude Code over SSH with automatic port forwarding | `/workspace` tutorial: deploy, Ports drawer, file drop over the SSH connection | claude code over ssh | Own site | Week 2 |
| 6 | Claude Code in WSL without the tmux setup | `/wsl` tutorial | claude code wsl | Own site | Week 2 |
| 7 | PowerShell objects deserve better than text | Grids, `$sel`, Pipeline X-ray, any command as a form | powershell object output terminal | Own site, r/PowerShell | Week 2 |
| 8 | Making a GUI terminal answer tmux commands | Why Claude Code agent teams open real tiles unmodified | tmux for claude code | Own blog, HN | Week 3-4 |
| 9 | Are your agents working or waiting on you? | Project view: work vs wait time, prompts linked to files and test runs | parallel claude code agents | Own blog, LinkedIn | Week 4 |
| 10 | Bash first, then PowerShell: one prompt, two shells | PsBash transpile-then-fallback and its edge cases | bash commands in powershell | Own blog | Later |
| 11 | What BeagleTerm can't do yet | Limits as a trust page, updated each release | (branded) | Own site, linked from README | With stable |
| 12 | 30 days after launch | Retrospective with real numbers only | (none) | Own blog | Day 30 |

### Outline: 1. Keep Claude Code running after you close the terminal

1. The problem in one paragraph: the agent is a child of the window.
2. Option 1, tmux on the host: four commands, mosh for flaky links, "this may be all you need".
3. What tmux leaves out: Windows sessions, which agent is waiting, answering from elsewhere.
4. Option 2, a terminal whose sessions live in a server: open the host (`/wsl`, `/workspace`), start `claude` or `/claude`, close the window, answer when it needs you.
5. Limits of option 2: Linux x64 hosts, SSH-only port forwarding, a reboot ends processes.

### Outline: 2. How BeagleTerm keeps terminals alive

1. The tmux model in a desktop app.
2. Reattach paints the screen, not the history: the measured 81 bytes and 31 KB, inline images, nested screens.
3. A disconnect releases a session, never closes it: the agent-chat bug and the release-or-destroy rule.
4. Upgrading the server without restarting terminals: `forkpty`, the master fd, `SCM_RIGHTS` plus pidfds, rollback, why not `execve`. Linux only; credit herdr.
5. The bug: `SIG_IGN` survives `exec`, so Ctrl+C was dead in remote terminals; `grep SigIgn /proc/<pid>/status`.
6. Where it stands: platforms and limits.

### Outline: 3. One inbox for every coding agent

1. The cost of checking on four agents by cycling terminals.
2. One set of five states, ordered by what they ask of you; stalled is measured from the last output.
3. Questions as cards: the plugin, option cards, interviews, plans, notices; silence is never an answer.
4. Answer once, cleared everywhere: one owner per item in the session server, first answer wins.
5. The phone client: Tailscale, QR pairing, default and opt-in permissions, revoke.
6. Compared with Claude Code Remote Control: when that is the simpler choice.
7. Limits.

## Announcement drafts

Drafts only; nothing has been posted or submitted. Each assumes v1.2.0 stable is out and the Quick start works. Lines marked \[IF STILL TRUE\] come out on the day if signing has landed. The same text is in the PR at `docs/marketing/drafts/announcements.md`.

Swap in the stable asset links (`releases/latest/download/...`) before posting.

### Show HN

**Title (HN allows 80 characters; this is 71):**

> Show HN: BeagleTerm – a terminal whose coding agents outlive the window

Alternates:

- Show HN: BeagleTerm – tmux-style sessions for Windows, WSL and SSH, with a GUI (78)
- Show HN: BeagleTerm – keep Claude Code running after you close the terminal (75)

**URL:** https://github.com/standardbeagle/beagle-term

**First comment (posted by the maker, immediately):**

> &#91;Maker: adjust the voice to your own.\] Hi HN. I build BeagleTerm at Standard Beagle, a small UX agency that also makes developer tools.
>
> The problem I started with: on Windows, closing or crashing the terminal took my shells and my coding agents with it. On Linux the answer is tmux, and if you already live in tmux you may not need this. I wanted the same model in a desktop app, including for the WSL distros and SSH boxes I work on.
>
> How it works: every terminal, agent chat, layout and history belongs to a session server process, and the window attaches to it. `/wsl` or `/workspace user@host` uploads and starts that server on the host the first time you connect (a self-contained build if the host has no .NET 10), so the remote side needs nothing installed. Reattaching paints the screen from a terminal emulator running in the server, so htop, vim and Sixel images come back as they were, not replayed from a log.
>
> The agent part grew out of running several Claude Code sessions at once and missing the one waiting on a permission prompt. Each terminal reports one of five states (disconnected, needs input, stalled, working, ready). An agent with the bundled plugin (skills + an MCP server) can ask you a decision as an option card, post "needs you", or put a table or a plan beside its terminal. An optional web host shows the same Inbox on your phone over your Tailscale tailnet. Answering anywhere clears it everywhere. The plugin installs for Claude Code, Codex, Gemini, opencode and Copilot.
>
> What it does not do yet, so nobody has to find out the hard way:
>
> - The client is Windows 11 x64 or Linux x64. macOS builds exist but are an untested preview.
> - Remote hosts must be Linux x64.
> - &#91;IF STILL TRUE\] The Windows installer isn't Authenticode-signed yet, so SmartScreen warns. The update feed is signed, and there is a portable zip and a source build.
> - Live upgrade of the session server without restarting terminals works on Linux only. On Windows an upgrade restarts the local server, and a running process does not survive that.
>
> Prior art I learned from: tmux, obviously, and herdr's `hc update`, which kept terminals alive through an upgrade before we did. Apache-2.0. The demo videos use scripted stand-in agents so they are repeatable, and the narration says so.
>
> I'll be here all day. I'd most like to hear what breaks on your machine.

### Reddit: r/ClaudeAI (Jan 13; check the live sidebar rules and flair first)

**Title:** I built an open-source terminal where Claude Code keeps running after you close the window, and its permission prompts reach your phone

> I run several Claude Code sessions at once, mostly in WSL and on a Linux box over SSH, and kept losing them to a closed terminal or missing the one stuck on a permission prompt. So we built BeagleTerm (Apache-2.0, Windows and Linux).
>
> What it does for Claude Code specifically:
>
> - Sessions live in a session server, the tmux model. Close the window and `claude` keeps running. `/wsl` and `/workspace user@host` deploy that server to the host for you.
> - Each terminal shows working / needs input / stalled / ready. A permission prompt lights the tab and raises a system notification if you're elsewhere.
> - Inside a BeagleTerm terminal Claude Code loads a plugin (skills + MCP) for that session only, writing no config. With it Claude can ask you a decision as an option card with its recommendation, post "done" / "needs you", or open its dev server in a browser panel.
> - Optional phone client over your Tailscale tailnet, paired with a one-time QR code. Answer on the phone and it clears on the desktop.
> - Agent teams work because BeagleTerm terminals answer tmux commands (split-window, send-keys, capture-pane...), so each teammate opens as a tile.
>
> Compared with Remote Control: Anthropic's Remote Control is simpler if you run one session and use the Claude app. This is for several agents (not only Claude), across several hosts, on your own machines.
>
> Limits: macOS is an untested preview, remote hosts must be Linux x64, \[IF STILL TRUE\] the Windows installer isn't code-signed yet.
>
> AI involvement: most commits are co-authored with Claude Code, and every change goes through the project's test suite. The demo video uses scripted stand-in agents so it is repeatable.
>
> Repo: github.com/standardbeagle/beagle-term. Happy to answer questions here.

Attach the agent-fleet mp4 (about 50 s).

### Reddit: r/commandline (Jan 14, text post, one clip)

**Title:** BeagleTerm: a GUI terminal built on the tmux model, with a server-side terminal emulator so reattach paints the screen instead of replaying output

Body: a four-paragraph version of article 2 (server-side screen: 50 redraw frames reattach in 81 bytes, 2000 scrolling lines in 31 KB; ownership vs lifetime; `SCM_RIGHTS` live upgrade on Linux; the `SIG_IGN` Ctrl+C bug), the limits list and the repo link. Credit tmux and herdr. No marketing adjectives.

### Reddit: r/selfhosted (Jan 6; ONLY in the weekly New Project Megathread)

> Project: BeagleTerm, a desktop terminal whose sessions run on your own machines (local, WSL, SSH), with an optional phone web host (`beagle-web`) reachable only on your Tailscale tailnet. No BeagleTerm account or cloud service.
>
> Repo / license: github.com/standardbeagle/beagle-term, Apache-2.0
>
> AI involvement: most commits are co-authored with Claude Code; every change goes through the project's test suite.

### Reddit: r/PowerShell (Jan 19, with article 7)

**Title:** A terminal where PowerShell output stays objects: sortable grids, ticked rows become $sel, a per-stage pipeline X-ray

Lead with the tick-and-pipe clip. Body: `ls -la | Select-Object -First 5` runs as bash through PsBash and keeps its objects; grids filter and sort, ticked rows become `$sel`; Pipeline X-ray; any command as a form. Limits and repo link.

### X / Bluesky thread (Jan 12, a few hours after Show HN; native video upload)

1. BeagleTerm is now public and open source (Apache-2.0). It's a desktop terminal whose shells and coding agents keep running after you close the window. Windows and Linux, plus WSL and SSH hosts. \[session-survival clip\]
2. It works like tmux. A session server owns every terminal, and the window attaches to it. Kill the app mid-build, reopen it, and the build and htop are still there, screen intact.
3. `/wsl` or `/workspace user@host` deploys that server to the host on first connect. Nothing to install there first.
4. Running several agents? Every terminal shows working / needs input / stalled / ready. The one waiting on a permission prompt lights its tab. \[agent-fleet clip\]
5. Agents with the bundled plugin can ask you a decision as an option card, post "needs you", or show a table beside their terminal. Claude Code, Codex, Gemini, opencode, Copilot.
6. Optional: answer them from your phone over your own Tailscale tailnet. Answer once, and it clears everywhere. \[phone clip\]
7. Limits: macOS is an untested preview, remote hosts must be Linux x64, \[IF STILL TRUE\] the Windows installer isn't code-signed yet. Repo + install: github.com/standardbeagle/beagle-term

Bluesky gets the same text; every post fits in 300 characters.

### LinkedIn (Standard Beagle page + founder repost, Jan 12)

> We've open-sourced BeagleTerm, the terminal our team uses to run coding agents all day.
>
> We're a UX agency, and the problem we kept seeing was a UX problem, not a model problem. Agents wait on people. A permission prompt sits in a tab nobody is looking at, and an hour goes by. So BeagleTerm gives every agent the same small set of states, and routes each "needs you" to one Inbox, on the desktop or on your phone. Answering in one place clears it everywhere.
>
> Underneath is a session server, the same idea as tmux. Your shells, builds and agents keep running after you close the window, on your machine, in WSL, or on an SSH host.
>
> It's free and Apache-2.0, for Windows and Linux. macOS is a preview. Link in the comments.
>
> \#DeveloperTools #AIagents #OpenSource

### Product Hunt (only after code signing and winget land)

- **Tagline (60 max; this is 56):** The terminal where your coding agents outlive the window
- **Description (260 max; this is 240):** A desktop terminal whose shells and AI coding agents keep running after you close it, on your machine, WSL or SSH hosts. Every agent's questions land in one Inbox, on desktop or phone. Claude Code, Codex, Gemini, Copilot. Free, open source.
- **Topics:** Developer Tools, Open Source, Artificial Intelligence, Terminal.
- **Gallery:** session-survival, agent-fleet, phone-terminals, asks-with-buttons and tick-and-pipe posters; the 45 s survival cut as the video.
- **Maker comment:** the Show HN first comment, shortened, with the same limits list.
- **Do not:** ask for upvotes anywhere, send "support us" DMs, or schedule while SmartScreen still warns.

## SEO keyword map and page plan

The first SEO task is a fix, not a page. The public guide's index, compare overview and limitations pages still say "Windows 11 x64 client only", "no Sixel" and "object tables do not sort", and the README, the code and the demo videos contradict all three. All five members called this a launch gate.

### Site structure (inside the Astro rebuild already in flight)

Everything sits under `dev.standardbeagle.com/beagle-term/`, one URL per topic:

- `/` landing page: hero loop, two differentiators, download buttons, status line.
- `/download/` per-OS install, checksums, SmartScreen note while it applies.
- `/use/<task>/` problem-first pages, which carry most keywords.
- `/guide/...` the existing Starlight guide, titled by task ("Reattach a detached desktop"), not by feature.
- `/compare/<x>/` honest comparison pages.
- `/blog/<slug>/` articles.
- `/videos/` every demo with its transcript.
- `/changelog/` release notes.

Each page opens with a plain answer of about 50 words, which helps both snippets and AI answer engines.

### Keyword to page

| Keyword | Intent | Page |
| --- | --- | --- |
| terminal for AI agents | evaluate | `/` |
| keep claude code running after closing terminal | solve | `/use/keep-claude-code-running/` (article 1) |
| run claude code remotely, claude code over ssh | solve | `/use/claude-code-over-ssh/` |
| claude code wsl | set up | `/use/claude-code-wsl/` |
| claude code on phone | set up | `/use/claude-code-on-phone/` (article 3), linking to `/guide/phone-access/` for setup |
| claude code notifications when it needs input | configure | `/guide/inbox/` |
| manage multiple coding agents, parallel claude code agents | learn | `/use/parallel-coding-agents/` |
| tmux for claude code | learn | `/use/claude-code-without-tmux/` |
| tmux for windows | solve | `/use/tmux-for-windows/` (article 4) |
| tmux alternative windows | compare | `/compare/tmux-zellij/` |
| persistent terminal sessions windows | solve | `/guide/sessions/` |
| powershell object output terminal | explore | `/use/powershell-objects/` |
| ssh automatic port forwarding terminal | configure | `/guide/ports/` |
| warp alternative open source | compare | `/compare/warp/` |
| conductor alternative windows | compare | `/compare/conductor-claude-squad/` |
| claude squad alternative | compare | `/compare/conductor-claude-squad/` |
| beagleterm download | install | `/download/` |

One intent gets one primary page. The phone article compares approaches and links to the guide for setup, so the two do not compete.

### Schema.org

- `SoftwareApplication` on `/` and `/download/`: `applicationCategory` DeveloperApplication, `operatingSystem` "Windows 11, Linux", `softwareVersion`, `downloadUrl`, `license`, `offers` at price 0. No `aggregateRating` until real reviews exist.
- `VideoObject` for every demo, with the transcript (the harness already writes captions).
- `TechArticle` for guide pages, `BlogPosting` for articles, `BreadcrumbList` everywhere, `Organization` for Standard Beagle with `sameAs`.
- `FAQPage` only for questions people have actually asked in Discussions or launch threads. Google shows FAQ rich results for few sites now, so its value is markup, not snippets.

### Backlinks

Checked on 2026-12-12 against each list's own repository:

| List | Status | Rule that matters |
| --- | --- | --- |
| [hesreallyhim/awesome-claude-code](https://github.com/hesreallyhim/awesome-claude-code) | active | Needs 100+ stars and a human-filed web issue form; no PRs, no `gh` |
| [punkpeye/awesome-mcp-servers](https://github.com/punkpeye/awesome-mcp-servers) | active | PR must link a glama.ai listing of the MCP server (`bctl mcp`) |
| [sirredbeard/awesome-wsl](https://github.com/sirredbeard/awesome-wsl) | active | Check its CONTRIBUTING before the PR |
| [rothgar/awesome-tmux](https://github.com/rothgar/awesome-tmux) | active | Fits the tmux-command compatibility |
| [e2b-dev/awesome-ai-agents](https://github.com/e2b-dev/awesome-ai-agents) | active | Agent tooling section |
| [quozd/awesome-dotnet](https://github.com/quozd/awesome-dotnet) | active | .NET desktop apps |
| [TheComputerM/awesome-svelte](https://github.com/TheComputerM/awesome-svelte) | active | Apps built with Svelte |
| [awesome-selfhosted](https://github.com/awesome-selfhosted/awesome-selfhosted) | active | Strict server criteria; `beagle-web` probably does not qualify, so skip unless it does |
| janikvonrotz/awesome-powershell, agarrharr/awesome-cli-apps | archived | Do not submit |

Also: AlternativeTo listings under Warp, tmux and Windows Terminal; a cross-link from the agnt, slop-mcp and lci READMEs; GitHub repo topics (today: desktop-app, dotnet, photino, powershell, ssh, svelte, terminal, wsl) gain `claude-code`, `ai-agents`, `coding-agents`, `tmux`, `mcp`; and the repo description changes from "a PowerShell backend" to the pitch.

### Comparison pages

Publish vs tmux and Zellij, vs Warp, and vs Claude Code desktop and Remote Control first, then herdr, Conductor and Claude Squad, and Windows Terminal. Every page keeps these rules:

- A "Choose X instead if…" box near the top. If that box cannot be filled honestly, the page is not ready.
- A "last verified" date, the version compared, and a source link for every competitor claim.
- BeagleTerm's own limits in the same table.
- An "Edit this page" link and a comparison-correction issue template.
- A re-check every quarter, monthly for Warp because it ships weekly. The guide's 2026-11-06 research is the starting point and needs a refresh before launch.

### Docs SEO

- Fix the three stale claims before any launch post.
- Put `rel=canonical` (or `noindex`) on the GitHub Pages devdocs where they duplicate the guide, so the two do not compete.
- Add `lastUpdated`, a sitemap, `llms.txt`, and 301 redirects for every guide URL the Astro rebuild moves.
- Quote error messages verbatim in docs, and give every slash command and `bctl` verb its own anchor.
- Keep the limitations page prominent and dated. "Does X support Y" searches land there.

## 30-day launch calendar

Ship v1.2.0 stable quietly, use the holiday weeks to get the pages indexed, and spend the one Show HN on Tuesday 2027-01-12. Fable proposed that date and three other members adopted it in the critique round. A Show HN in the week after stable would run into the Dec 19 to Jan 4 slump, when few readers and few commenters are around.

_The Claude Doc version draws this calendar as a timeline; the table below has the same dates._

| Date | What | Note |
| --- | --- | --- |
| Dec 14-16 | Fix the guide's index, compare overview and limitations pages; add repo topics and the new description; enable Discussions with categories | Hard gate |
| Dec 15 (Tue) | v1.2.0 stable published; README links move to `releases/latest/download/` | Date to confirm |
| Dec 15-18 | 3-5 people install on clean Windows and Ubuntu machines and file what breaks; ask for feedback only, never votes | Hard gate |
| Dec 16 | Article 1 and the `/use/` pages live; sitemap submitted to Search Console and Bing |  |
| Dec 18 | Article 4 (tmux for Windows) |  |
| Dec 14-22 | Cut the hero loop; record remote-in-one-command in the container stack | #109 harness |
| Dec 19 - Jan 4 | Holidays: refresh and publish compare pages, upload the YouTube playlist, pin the macOS testers thread. No launch posts |  |
| Jan 5 (Tue) | Go / no-go: stable out, guide fixed, Quick start works on clean machines, limits block in README, disclosure captions in every clip | Decision |
| Jan 6 (Wed) | r/selfhosted weekly New Project Megathread entry, with the AI Involvement field filled in | Megathread only |
| Jan 12 (Tue), about 8-9 am ET | Show HN with the maker's first comment; maker in the thread all day. X, Bluesky and LinkedIn a few hours later | One shot |
| Jan 13 (Wed) | r/ClaudeAI post (read that day's sidebar rules); article 3 published |  |
| Jan 14 (Thu) | r/commandline text post on the architecture |  |
| Jan 19 (Tue) | r/PowerShell with article 7; newsletter pitches start, one personal note each |  |
| Jan 20 (Wed) | Article 2 on the blog; submit it to HN as a regular story about a week later, never as a second Show HN |  |
| Feb, conditional | Product Hunt, only once Authenticode signing and winget are live | Decision |

## Metrics

No baselines exist, so the day before Show HN is day zero. Record every number below then, review daily in launch week and weekly to day 90, and set targets only after two weeks of real data. No telemetry is added for the launch. Any usage measurement would be an explicit, opt-in, separate decision.

| Metric | How to measure | Why |
| --- | --- | --- |
| Downloads per asset and OS | GitHub Releases API `download_count` on beagle-term-releases, snapshotted daily by a script (GitHub keeps only totals) | Demand by platform; installer vs portable vs Linux |
| Stars, forks, referrers, unique visitors | GitHub Insights Traffic, exported weekly (it keeps 14 days) | Interest, and which channel sent it |
| Organic impressions, clicks, position per mapped keyword | Google Search Console and Bing Webmaster Tools against the keyword table | Whether the SEO pages work; Bing matters for Windows users |
| Site visits and download-button clicks | Privacy-friendly analytics on the Astro site, UTMs on newsletters and YouTube only | Landing-to-download conversion |
| Launch-post outcomes | HN points, comments and time on the front page; Reddit score and comment count; logged by hand at T+24 h | Which story landed |
| Video retention | YouTube Studio average percentage viewed; GitHub gives no README video stats | Which demo holds attention |
| Install friction | Issues and Discussions labelled `install`, `smartscreen`, `macos-request`, `docs-mismatch`, per 100 downloads | The launch's most likely failure |
| "What did you expect to survive that didn't?" | Answers in a pinned Discussion | Real persistence failures and misleading copy |
| Community health | Median time to first maintainer response, non-maintainer posters per week, external PRs | Whether the project looks alive |
| Backlinks | Search Console links report plus a log of awesome-list submissions and outcomes | Durable SEO |

## How the council worked, and where it disagreed

Five members wrote proposals independently from the same research brief: opus (Claude Opus), astra (GPT-6.3 Astra), neon (Gemini 4 Neon), fable (Claude Fable) and glm (GLM-5.3). Each then scored the other four, anonymised, on six weighted attributes: accuracy x2; audience fit, effort vs impact and community norms x1.5; SEO and originality x1. Every product claim in this plan was then checked against the repository and its guide.

| Member | Weighted median (of 10) | Strongest contribution |
| --- | --- | --- |
| fable | 8.72 | Launch timing (Show HN Jan 12, nothing Dec 19 to Jan 4), hard go/no-go gates, testers for feedback only |
| astra | 8.50 | Recovery as the first metric; the "What did you expect to survive that didn't?" thread |
| opus | 8.29 | The unscripted remote-in-one-command clip; engineering article angle |
| neon | 7.06 | Docs consolidation with canonical tags, a release-checklist gate, the pinned macOS testers thread |
| glm | 6.88 | Articles and compare pages live before Show HN |

### Where all five agreed

- Lead with persistence; the agent inbox is the second beat; PowerShell gets its own channel.
- Fix the stale guide pages before any launch post.
- Animated WebP hero plus short mp4 clips, with scripted agents disclosed in captions and text.
- GitHub Discussions rather than Discord.
- No vote solicitation anywhere; r/selfhosted only through its megathread.
- Product Hunt only after signing and winget.
- Comparison pages that are dated and say "choose X instead if...".
- Credit tmux and herdr, and put the limits up front.

### Disagreements and how they were resolved

| Question | Positions | Resolution |
| --- | --- | --- |
| When to post Show HN | glm and neon: with stable in December. fable, then astra, opus and glm in critique: Tue 2027-01-12 | Jan 12. Ship stable quietly; use the holiday weeks for pages and video. Decision for you below. |
| Wait for code signing? | astra: postpone Show HN until signed. Others: launch unsigned with the warning stated | Launch unsigned with a disclosed limit, gated on clean-machine installs. Decision for you below. |
| Product Hunt timing | glm: day 1. Everyone else: after signing | After signing and winget. |
| Hero video | Three members proposed a hero stitched from several videos | Rejected in critique: unreadable at 15 s, and a splice can read as one real session. Hero is one continuous survival take; the agent story is clip 2. |
| Pitch line | Three candidates (see Positioning) | Recommended: "The terminal where your shells and coding agents keep running after you close it." Decision for you below. |
| Fleet as an audience | One member proposed it | Rejected: few readers run fleets; fleet features appear only as agent-team examples. |

### Claims the council got wrong, in both directions

- **Flagged as invented, but real.** Two critics called the Ctrl+C `SIG_IGN` bug and the problem-report flow fabricated because the brief did not mention them. Both are in the repository (`AGENTS.md` and the guide's problem-report page) and stay in.
- **Sounded plausible, but unsupported.** "Unlimited remote sessions", "no competitor offers grids", "nobody owns Windows", and a close-kill-update slogan that implies Windows live upgrade, which is not built. All four were cut.
- **Internals as keywords.** "File descriptor handover" stays in the engineering article, where it is accurate, and out of the keyword map, since nobody searches for it.

Rejected outright: a day-0 five-channel blast, biweekly YouTube office hours, submissions to archived awesome-lists, and counting update-feed requests as installs without a privacy note.

## Decisions needed

These are yours; the plan assumes the recommended option for each.

1. **Show HN date.** Recommended: Tue 2027-01-12. The alternative is the week of stable, Dec 15-18, which runs into the holiday slump.
2. **Launch before code signing?** Recommended: yes, with the SmartScreen warning stated in the first comment, if 3-5 clean-machine installs succeed. The alternative is to hold Show HN until signing lands, which has no date.
3. **Pitch line.** Recommended: "The terminal where your shells and coding agents keep running after you close it." Alternatives: "A persistent terminal for coding agents that tells you when they need you" (agent-first), or "The terminal where coding agents keep running, and ask you when they need you" (both halves).
4. **Product Hunt.** Recommended: after signing and winget, likely February. The alternative is to skip it.
5. **Fix the stale guide pages now.** They still say Windows 11 only, no Sixel, and that object tables do not sort. Recommended: yes, as a separate PR this week; it is the hard gate for every other step.
6. **Who posts.** Show HN and Reddit need a named maker account that stays in the thread all day. Choose the person.

## Sources

Product claims were checked against the beagle-term repository on 2026-12-12: `README.md`, `AGENTS.md`, `docs/design/live-upgrade.md`, `docs/design/shared-attention.md`, the `site/guide` pages, and the demo-video PRs #109 and #115. Market facts are from dated public sources:

- Warp: Oz launch (2026-02-10), Claude Code and Codex orchestration (2026-03-31), open-source ADE (2026-04-28), BYOK on the free plan (2026-05-20). Warp's blog and changelog.
- Claude Code: desktop redesign (2026-04-14) and Remote Control (February 2026, paid plans, one remote session per instance). Anthropic's announcements and Claude Code docs.
- Ghostty 1.3 (2026-03-09), Zellij 0.44 (Windows support, web client), Wave v0.14.x: each project's release notes.
- Show HN agent multiplexers in 2026: hrdx (2026-08-27), Corgi (2026-10-23), mulmoterminal, Agent Terminal. Hacker News.
- Vibe Kanban: Bloop shut down April 2026, project community-maintained. Project README.
- Community rules: Hacker News Show HN guidelines; r/selfhosted New Project Megathread rules (projects under 3 months old, AI Involvement field).
- GitHub README media behaviour: GitHub Docs on attaching files and video.
- Awesome-list status: GitHub API, checked 2026-12-12.
