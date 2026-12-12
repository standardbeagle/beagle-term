# BeagleTerm web: information architecture and content plan

Status: v2.1, 2026-12-12 (v1 revised after two critique rounds; changes listed in the appendix). Owner: docs. Applies to the single Astro Starlight 0.42 site at
`https://dev.standardbeagle.com/beagle-term/` (the mechanical migration on branch
`docs/astro-unified-site`, `site/`) and to BeagleTerm's entry on the hub `https://dev.standardbeagle.com/`.

This plan turns two sites (the Starlight user guide at `/beagle-term/guide/` and the Docusaurus developer
docs at `/beagle-term/docs/`) into one site with five kinds of page: a landing page and a download page
that convert; problem-first `/use/<task>/` pages and `/compare/<x>/` pages that carry most search
traffic; the task-titled user guide under `/guide/`; the developer docs under `/docs/`, still rendered
from the repo's `docs/` folder; and `/blog/` and `/changelog/`. It follows the marketing launch plan
(`docs/marketing/launch-plan.md`, PR #249) for pitch, audiences, keyword-to-page assignments and
comparison rules. It keeps every URL that is live today wherever it can: 5 user-guide URLs and 9
developer-docs URLs move, each with a redirect that ships in the same PR as its target page (§6.1),
and nothing else does. Every product claim below traces to a repo file; anything that does not is
marked **NEEDS SOURCE**. No title or meta description carries a version number or a release channel;
those come from `site/src/data/release.mjs` (§3).

**Positioning line (launch plan, Decisions §3):** *The terminal where your shells and coding agents
keep running after you close it.* Persistence leads; the agent Inbox (questions as cards, one Inbox,
answers from a phone) is the second beat; PowerShell object grids are a separate channel, never the
headline. The launch plan's Positioning section also carries a 14-word variant ("The terminal where
coding agents keep running, and ask you when they need you"); this plan uses the Decisions line,
which the fact pack confirms, until the product owner picks (§10, decision 1).

---

## 1 Audiences and jobs-to-be-done

Ranked as in the launch plan. The council's five generic roles (evaluator, installer, daily user,
agent author, contributor) map onto the ranked segments; the role column says which.

| # | Audience | Role | Top 3 jobs | Entry page | Converting page → next step |
|---|---|---|---|---|---|
| 1 | Windows and WSL developers running Claude Code or other agent CLIs | evaluator → installer | 1. Stop losing an agent when the window closes. 2. Check it runs on their OS and hosts, and what it cannot do. 3. Install without fuss (SmartScreen, .NET). | `/`, `/use/keep-claude-code-running/`, `/use/claude-code-wsl/` | `/download/` → `/guide/first-session/` |
| 2 | Developers running several agents in parallel | daily user | 1. See which agent is waiting on them. 2. Answer questions without cycling terminals. 3. Run agent teams as tiles. | `/use/parallel-coding-agents/`, `/guide/inbox/` | `/guide/first-agent/` → `/guide/agents/plugin/` |
| 3 | Developers with agents on a remote Linux box over SSH | daily user | 1. Run the agent next to the code on the host. 2. Reach the host's dev server from the local browser. 3. Drop files onto the host. | `/use/claude-code-over-ssh/` | `/guide/features/remoting/` → `/guide/features/port-forwarding/` |
| 4 | PowerShell power users | evaluator → daily user | 1. Get objects as grids they can sort, filter and group. 2. Use bash syntax on the same prompt. 3. Keep long jobs alive. | `/use/powershell-objects/` | `/guide/features/live-output/` → `/download/` |
| — | Agent authors (`beaglectl`, MCP) | agent author | 1. Give an agent the MCP server and skills. 2. Script terminals and long operations. 3. Have agents ask the user and message each other. | `/guide/agents/plugin/`, `/guide/reference/mcp-tools/` | `/guide/reference/beaglectl/` → `/guide/agents/teams/` |
| — | Contributors | contributor | 1. Build and test from source with `tman`. 2. Understand the session server and transports. 3. Find the protocol or plugin contract. | `/docs/` | `/docs/contributing/` → GitHub |
| — | Phone users (subset of 1-3) | daily user | 1. Pair a phone over Tailscale. 2. Answer agents away from the desk. 3. Limit what each device may do. | `/guide/features/phone-access/` (P0); `/use/claude-code-on-phone/` from P1 | `/guide/features/phone-access/` |

macOS-first developers are not a target until a Mac build has been tested (launch plan). The site says
"macOS preview" in body copy only, never in a title, and offers no macOS download button.

**Conversion goal and how it is read.** The goal stays a verified close-and-reopen (launch plan Top 10,
item 9), but nothing can measure it: BeagleTerm's own code has no analytics (fact pack §Telemetry) and
the site has none decided (§10.6). It is a qualitative goal, checked in launch-thread replies and
issues. The numbers actually read are: (1) per-asset download counts on the GitHub releases of
`standardbeagle/beagle-term-releases`; (2) if §10.6 approves a privacy-preserving page counter, views
of `/guide/first-session/` and click-through to `/guide/first-agent/`. `/privacy/` states whichever is true.

---

## 2 Site map

Paths are relative to `/beagle-term/`. **Status:** NEW (no page today), KEEP (edit in place), REWRITE
(same URL, substantial change), MOVE (new URL, redirect from old). **P0** = before Show HN
(2027-01-12), **P1** = launch month, **P2** = later. **File** is the physical path on the
`docs/astro-unified-site` layout: `site/...` for site files, `docs/...` for the repo's developer docs
that `site/src/loaders/repo-docs.ts` renders at `/docs/<path>/`.

```
/                                      REWRITE P0  site/src/data/landing.mjs + site/src/pages/index.astro
download/                              NEW     P0  site/src/content/docs/download.md (drafted) + site/src/data/release.mjs (NEW)
changelog/                             NEW     P0  site/src/pages/changelog.astro (built from GitHub releases)
privacy/                               NEW     P0  site/src/content/docs/privacy.md (drafted; M blocked, §5.1)
llms.txt, llms-full.txt                KEEP    P0  site/src/pages/llms.txt.ts, llms-full.txt.ts (+ copies at guide/, §6.1)
videos/                                NEW     P2  site/src/pages/videos.astro

use/                                   NEW     P0  site/src/content/docs/use/index.md        (drafted; lists shipped pages only)
  keep-claude-code-running/            NEW     P0  site/src/content/docs/use/keep-claude-code-running.md   (article 1, as drafted)
  tmux-for-windows/                    NEW     P0  site/src/content/docs/use/tmux-for-windows.md           (article 4, drafted)
  claude-code-on-phone/                NEW     P1  site/src/content/docs/use/claude-code-on-phone.md       (article 3, launch week)
  claude-code-over-ssh/                NEW     P1  site/src/content/docs/use/claude-code-over-ssh.md       (article 5)
  claude-code-wsl/                     NEW     P1  site/src/content/docs/use/claude-code-wsl.md            (article 6)
  parallel-coding-agents/              NEW     P1  site/src/content/docs/use/parallel-coding-agents.md
  powershell-objects/                  NEW     P1  site/src/content/docs/use/powershell-objects.md         (article 7)
  claude-code-without-tmux/            NEW     P2  site/src/content/docs/use/claude-code-without-tmux.md   (article 8)

compare/                               MOVE    P0  site/src/content/docs/compare/index.md        (moved from guide/compare/overview; redrafted)
  tmux-zellij/                         NEW     P0  site/src/content/docs/compare/tmux-zellij.md  (drafted; head-to-head)
  warp/                                NEW     P0  site/src/content/docs/compare/warp.md         (drafted)
  agent-clis/                          MOVE    P0  site/src/content/docs/compare/agent-clis.md   (moved; fix "No MCP server")
  terminals/                           MOVE    P0  site/src/content/docs/compare/terminals.md    (moved as-is; round-up, refreshed P1)
  multiplexers/                        MOVE    P0  site/src/content/docs/compare/multiplexers.md (moved as-is; becomes the remote-tools round-up, P1)
  shells/                              MOVE    P0  site/src/content/docs/compare/shells.md       (moved as-is; refreshed P2)
  claude-code-remote-control/          NEW     P1  site/src/content/docs/compare/claude-code-remote-control.md (only after dated research, §10.5)
  windows-terminal/                    NEW     P1  site/src/content/docs/compare/windows-terminal.md
  conductor-claude-squad/              NEW     P1  site/src/content/docs/compare/conductor-claude-squad.md
  herdr/                               NEW     P0  site/src/content/docs/compare/herdr.md        (drafted v2.1; Herdr app 0.1.21 / herdr-core 0.1.23 / TUI v0.9.5)
  rex/                                 NEW     P0  site/src/content/docs/compare/rex.md          (drafted v2.1; Superlogical's Rex, built on libghostty)
  wave/                                NEW     P2  site/src/content/docs/compare/wave.md
  wezterm/                             NEW     P2  site/src/content/docs/compare/wezterm.md

blog/                                  NEW     P1  site/src/pages/blog/index.astro + site/src/content/blog/ (ships with article 2)
  how-beagleterm-keeps-terminals-alive/ NEW    P1  site/src/content/blog/how-beagleterm-keeps-terminals-alive.md (article 2, as drafted)

guide/                                 REWRITE P0  site/src/content/docs/guide/index.mdx  (start-here index, no splash)
  install/                             REWRITE P0  site/src/content/docs/guide/install.md
  first-session/                       REWRITE P0  site/src/content/docs/guide/first-session.md  (titled "Quick start")
  first-agent/                         NEW     P0  site/src/content/docs/guide/first-agent.md
  inbox/                               NEW     P0  site/src/content/docs/guide/inbox.md
  features/persistence/                REWRITE P0  site/src/content/docs/guide/features/persistence.md
  features/live-output/                REWRITE P0  site/src/content/docs/guide/features/live-output.mdx
  features/remoting/                   REWRITE P1  site/src/content/docs/guide/features/remoting.md
  features/port-forwarding/            KEEP    P1  site/src/content/docs/guide/features/port-forwarding.md
  features/file-transfer/              KEEP    P1  site/src/content/docs/guide/features/file-transfer.md  (absorbs docs/features/remote-files)
  features/background-and-dock/        REWRITE P1  site/src/content/docs/guide/features/background-and-dock.md (absorbs docs/features/background-jobs)
  features/bash/                       KEEP    P2  site/src/content/docs/guide/features/bash.md
  features/secrets/                    NEW     P1  site/src/content/docs/guide/features/secrets.md (absorbs docs/features/secrets-backup)
  features/phone-access/               KEEP    P1  site/src/content/docs/guide/features/phone-access.md
  features/coding-agents/              REWRITE P0  site/src/content/docs/guide/features/coding-agents.md (absorbs docs/features/ai-integration)
  features/agents-in-beagleterm/       KEEP    P1  site/src/content/docs/guide/features/agents-in-beagleterm.md
  agents/plugin/                       NEW     P0  site/src/content/docs/guide/agents/plugin.md
  agents/hooks/                        NEW     P1  site/src/content/docs/guide/agents/hooks.md
  agents/teams/                        NEW     P1  site/src/content/docs/guide/agents/teams.md
  reference/beaglectl/                 NEW     P0  site/src/content/docs/guide/reference/beaglectl.md (hand-written + drift check, §5.3)
  reference/mcp-tools/                 NEW     P0  site/src/content/docs/guide/reference/mcp-tools.md (hand-written at P0)
  reference/limitations/               REWRITE P0  site/src/content/docs/guide/reference/limitations.md
  reference/slash-commands/            NEW     P1  site/src/content/docs/guide/reference/slash-commands.md
  reference/configuration/             NEW     P1  site/src/content/docs/guide/reference/configuration.md (absorbs docs/getting-started/configuration)
  reference/environment/               KEEP    P1  site/src/content/docs/guide/reference/environment.md
  reference/paths/                     NEW     P1  site/src/content/docs/guide/reference/paths.md
  reference/auto-update/               KEEP    P1  site/src/content/docs/guide/reference/auto-update.md
  reference/problem-report/            KEEP    P2  site/src/content/docs/guide/reference/problem-report.md
  troubleshooting/                     NEW     P0  site/src/content/docs/guide/troubleshooting.md (drafted; install-critical)
  faq/                                 NEW     P1  site/src/content/docs/guide/faq.md (drafted; publish once questions are real)

docs/                                  REWRITE P0  docs/index.mdx
  contributing/                        NEW     P1  CONTRIBUTING.md (second glob loader; see §5.5)
  architecture/session-server/         NEW     P1  docs/architecture/session-server.md
  architecture/capability-plane/       KEEP    P2  docs/architecture/capability-plane.md
  architecture/git-rpc-authority/      KEEP    P2  docs/architecture/git-rpc-authority.md
  features/session-server-deployment/  KEEP    P2  docs/features/session-server-deployment.md
  api/overview/, api/messages/, api/plugin-api/                       KEEP P2  docs/api/*.md
  protocols/program-question/          KEEP    P2  docs/protocols/program-question.md (absorbs design notes)
  protocols/program-edit/              KEEP    P2  docs/protocols/program-edit.md
  plugins/development/                 KEEP    P2  docs/plugins/development.md (absorbs guides/plugin-development)
  plugins/manifest/                    KEEP    P2  docs/plugins/manifest.md
  guides/ai-cli-hooks/, guides/agent-templates/, guides/deliver-to-agent/  KEEP P2  docs/guides/*.md
  features/<24 remaining pages>/       KEEP    P2  docs/features/*.md (list in §6)
  stories/production-user-journeys/, stories/session-user-stories/      KEEP P2  docs/stories/*.md
  auto-update/                         KEEP    P2  docs/auto-update.md (the release pipeline; user half lives in guide)
  current-source-security-verification/ KEEP   P2  docs/current-source-security-verification.md
```

**Decisions behind the map (one line each):**

- **`/guide/` and `/docs/` stay.** Every live URL keeps working with zero redirects except the 14 in
  §6. The council's `get-started/`, `features/` and `dev/` re-rooting would have moved ~75 URLs.
- **Existing guide slugs win over the launch plan's short guide slugs.** The launch plan names
  `/guide/sessions/`, `/guide/ports/` and `/guide/phone-access/`; this plan keeps
  `/guide/features/persistence/`, `/guide/features/port-forwarding/` and `/guide/features/phone-access/`
  (live, indexed, linked from the README) and assigns those keywords to them. New guide pages
  (`/guide/inbox/`, `/guide/first-agent/`) take the launch plan's flat form.
- **`/compare/` and `/use/` are top level**, as the launch plan sets. The five existing compare pages
  move (5 redirects); comparisons are evaluation pages, not guide steps. **Done in the worktree:** the
  five files are already `git mv`'d to `site/src/content/docs/compare/{index,terminals,multiplexers,shells,agent-clis}.md`
  (commit `2ea97c01`), so every compare MOVE is P0 and keeps its file name. `terminals`, `multiplexers`
  and `shells` move as-is and are refreshed at their own priority.
- **No `/compare/remote-tools/` page (changed in v2).** v1 split `multiplexers` into `tmux-zellij` plus a
  new `remote-tools`. Since `multiplexers.md` now sits at `/compare/multiplexers/`, it keeps that URL and
  becomes the remote-tools round-up (mosh, Eternal Terminal, VS Code Remote-SSH, Termius) once the
  tmux/Zellij rows leave it for the head-to-head. One fewer new URL, and nothing is dropped in between.
- **The `/use/` index is P0** because the top nav links it on launch day; it lists only shipped pages.
- **Link rule (new in v2): a page links only to pages that exist at its priority or earlier.** Pages
  live today count as P0. Until a later target ships, the link goes to the existing page that covers the
  topic (usually a `/guide/features/` page), and the PR that ships the target adds the links to it. The
  same rule governs the top nav, the sidebar, footer and the `/use/`, `/compare/` and `/blog/` indexes:
  they list shipped pages only. §5 briefs are written to this rule; "(from P1)" marks a link to add later.
- **Troubleshooting moves to P0, FAQ stays P1 (v2).** `/guide/install/` needs a page for SmartScreen and
  `dotnet` errors on launch day, and `troubleshooting.md` is already drafted. The FAQ draft waits for
  questions people actually ask (LP Schema.org rule).
- **`/blog/` moves to P1 with article 2 (v2).** At P0 it would hold no post of its own (articles 1 and 3
  canonicalise to `/use/`), so the `'/blog': '/'` redirect stays until the index ships.
- **Quick start keeps the URL `/guide/first-session/`** and changes its title to "Quick start". All four
  council members wanted a `quick-start/` slug; the redirect is not worth a low-value branded keyword.
- **SSH and WSL get problem pages, not separate guide pages.** Three members split `remote/ssh/` and
  `remote/wsl/`; the launch plan gives those intents to `/use/claude-code-over-ssh/` and
  `/use/claude-code-wsl/`, so a second SSH page would compete. `guide/features/remoting/` stays the one
  reference for connection kinds.
- **Developer-only docs stay where they are.** Only docs pages whose content is a user task move into the
  guide, and only when no code links to them (§6). `docs/features/project-config.md`,
  `docs/guides/ai-cli-hooks.md` and `docs/guides/agent-templates.md` are linked from source files and
  stay; the guide pages link to them.

**`docs/design/**`:** stays excluded by the loader (`'!design/**'` in `repo-docs.ts`), has no URL and
no redirect, and is linked from `/docs/contributing/` as "Design records (in the repository)" pointing
at the GitHub tree. The same exclusion must be added for **`docs/marketing/**`** (the launch plan and
drafts, merged to main in PR #249 after the migration branch was cut) and **`docs/content/**`** (this
plan's own home): without it the loader's `**/*.{md,mdx}` glob publishes them at
`/docs/marketing/...`. This is a P0 fix (§8, item 1).

---

## 3 Navigation and sidebar order

**Developer docs are a separate sidebar topic, not a group.** Three of four council members chose this
(astra preferred one sidebar). Use the `starlight-sidebar-topics` plugin with two topics, **User
guide** and **Developers**, sharing one Pagefind search. Before adopting it, check the plugin release
that supports `@astrojs/starlight` 0.42.10; if none does, keep today's two top-level groups
(`User guide`, `Developer docs`, collapsed) in `site/astro.config.mjs` and revisit. Either way the
user never scrolls past ~40 developer pages, and the developer's sidebar stays autogenerated from
`docs/` folders as it is today.

**Top nav** (Starlight header, `site/astro.config.mjs` `social` plus a custom `Header` override):

| Order | Label | Target |
|---|---|---|
| 1 | BeagleTerm logo | `/` |
| 2 | Use cases | `/use/` |
| 3 | Guide | `/guide/` |
| 4 | Compare | `/compare/` |
| 5 | Blog (from P1, when article 2 ships) | `/blog/` |
| 6 | Developers | `/docs/` |
| 7 | GitHub icon | `github.com/standardbeagle/beagle-term` |
| 8 | **Download** (button) | `/download/` |

The landing page (`index.astro`, `Landing.astro` layout), `/changelog/`, `/blog/` and `/videos/` use the
same header without a sidebar. `/download/` and `/privacy/` are Starlight content pages (`.md`) and keep
the sidebar. Every nav, sidebar and footer entry appears only once its page ships (§2 link rule).

**User guide topic, sidebar groups in order:**

| # | Group | Pages, in order |
|---|---|---|
| 1 | Start here | Overview (`guide/`) · Install · Quick start (`first-session`) · Your first agent |
| 2 | Use cases | Keep Claude Code running · Claude Code over SSH · Claude Code in WSL · Claude Code on your phone · Parallel coding agents · tmux for Windows · PowerShell objects · Claude Code without tmux |
| 3 | Sessions and hosts | Persistence · Remoting (WSL and SSH) · Port forwarding · File transfer · Background work and the dock |
| 4 | Agents | Coding agents · Inbox · Agents in BeagleTerm · Agent plugin and MCP · Agent hooks · Agent teams |
| 5 | Output and shell | Live output · Cross-platform bash |
| 6 | More features | Secrets · Phone access |
| 7 | Reference | beaglectl · MCP tools · Slash commands · Configuration · Environment variables · Paths · Auto-update · Limitations · Problem report |
| 8 | Compare (collapsed) | Overview · tmux and Zellij · Warp · Agent CLIs · Other terminals · Multiplexers and remote tools · Shells · (from P1) Claude Code Remote Control · Windows Terminal · Conductor and Claude Squad · (P2) herdr · Wave · WezTerm |
| 9 | Help | Troubleshooting · Privacy · Changelog (link) · (from P1) FAQ |

**Developers topic, sidebar groups in order** (autogenerated within each group):

| # | Group | Source |
|---|---|---|
| 1 | Overview | `docs/index.mdx` |
| 2 | Contributing | `CONTRIBUTING.md` (via a second glob loader, id `docs/contributing`, §5.5; P1), `docs/current-source-security-verification.md`, `docs/auto-update.md` (titled "Releases and the update feed") |
| 3 | Architecture | `docs/architecture/*` plus `docs/features/session-server-deployment.md` |
| 4 | Protocols and APIs | `docs/api/*`, `docs/protocols/*`, `docs/features/terminal-socket-protocol.md`, `docs/features/program-status.md` |
| 5 | Agent and automation internals | `docs/guides/*`, `docs/features/{process-messaging,events,term-watch,browser-watch,readonly-terminals,surfaces,fleet-*,provenance,shutdown-alerts,checks}.md` |
| 6 | UI and features internals | `docs/features/{widgets,terminal-modes,focus,git-integration,notifications,smart-completions,http-client,project-view,project-config}.md` |
| 7 | Plugins | `docs/plugins/*` |
| 8 | Testing | `docs/features/{e2e-testing-barriers,performance-profiling}.md` |
| 9 | Stories | `docs/stories/*` |

Groups 5-8 need explicit item lists because `docs/features/` mixes them; the alternative (moving files
into subfolders) would change URLs and break source-code links, so the grouping lives in config.

**Footer:** Download · Changelog · Privacy · Limitations · GitHub · Security policy (`SECURITY.md`) ·
Apache-2.0 · Standard Beagle hub (`https://dev.standardbeagle.com/`).

**One release source.** The release tag, its channel (beta or stable), the Windows asset names (a beta
carries `BeagleTerm-beta-win-*`, a stable release `BeagleTerm-win-*`), the Linux archive name and
whether winget is listed live in `site/src/data/release.mjs` (NEW). They appear on `/`, `/download/`,
`/guide/install/`, `/guide/reference/limitations/`, `/changelog/` and the landing JSON-LD. Add the file
to `FILES` in `scripts/check-install-links.sh` (and drop `docs/getting-started/installation.md` from it
when that file is retired), so `--bump` stays the only way to change it. Content pages that are plain
`.md` (`download.md`, `install.md`) cannot import it: either rename them `.mdx` and import the values,
or list them in `FILES` too so `--bump` rewrites their links. Either way, **no title or meta description
names a version or a channel**, and every channel-dependent sentence (CTA "Download the beta", "there
is no stable release yet", the `releases/latest` note, winget) is written in both a beta and a stable
variant, selected by `release.mjs` or swapped by `--bump`. Stable is planned for the week of Dec 15,
before Show HN; the copy must not need a rewrite that week.

**`llms.txt`.** The unified site emits `/beagle-term/llms.txt` and `llms-full.txt`
(`site/src/pages/llms{,-full}.txt.ts`). The old guide served the same files at
`/beagle-term/guide/llms.txt` and `llms-full.txt` (`site/guide/src/pages/` on `origin/main`); a `.txt`
cannot be meta-refreshed, so add two endpoints under `site/src/pages/guide/` that return the same body,
and add both URLs to `site/scripts/old-urls.txt`.

**Last updated.** `astro.config.mjs` sets `lastUpdated: false`. Turn it on (the build checkout then
needs full git history) so `/compare/*` and `/guide/reference/limitations/` show a date beside their
`ResearchNote`.

---

## 4 Keyword-to-page map

One primary page per intent. Rows marked **LP** are set by the launch plan; the page differs from the
launch plan only where marked **(deviation)** and §2 gives the reason. No search-volume data was
available; validate before locking titles.

| # | Keyword | Intent | Page |
|---|---|---|---|
| 1 | terminal for AI agents **LP**; secondary: terminal for claude code (moved from row 24, v2) | commercial | `/` |
| 2 | beagleterm | navigational | `/` |
| 3 | beagleterm download **LP** | transactional | `/download/` |
| 4 | install beagleterm linux / windows | transactional | `/guide/install/` |
| 5 | keep claude code running after closing terminal **LP** | informational (solve) | `/use/keep-claude-code-running/` |
| 6 | claude code over ssh, run claude code remotely **LP** | informational (solve) | `/use/claude-code-over-ssh/` |
| 7 | claude code wsl **LP** | informational (set up) | `/use/claude-code-wsl/` |
| 8 | claude code on phone **LP** | informational | `/use/claude-code-on-phone/` |
| 9 | claude code notifications when it needs input **LP** | informational (configure) | `/guide/inbox/` |
| 10 | parallel claude code agents, manage multiple coding agents **LP** | informational | `/use/parallel-coding-agents/` |
| 11 | tmux for claude code **LP** | informational | `/use/claude-code-without-tmux/` |
| 12 | tmux for windows **LP** | informational (solve) | `/use/tmux-for-windows/` |
| 13 | tmux alternative windows **LP** | commercial | `/compare/tmux-zellij/` |
| 14 | persistent terminal sessions windows **LP** | informational | `/guide/features/persistence/` (deviation: LP `/guide/sessions/`) |
| 15 | powershell object output terminal **LP** | informational | `/use/powershell-objects/` |
| 16 | ssh automatic port forwarding terminal **LP** | informational | `/guide/features/port-forwarding/` (deviation: LP `/guide/ports/`) |
| 17 | warp alternative open source **LP** | commercial | `/compare/warp/` |
| 18 | conductor alternative windows, claude squad alternative **LP** | commercial | `/compare/conductor-claude-squad/` |
| 19 | claude code remote control alternative | commercial | `/compare/claude-code-remote-control/` |
| 20 | windows terminal alternative | commercial | `/compare/windows-terminal/` |
| 21 | wezterm vs beagleterm | commercial | `/compare/wezterm/` |
| 22 | beagleterm alternatives | commercial | `/compare/` |
| 23 | mosh alternative windows | commercial | `/compare/multiplexers/` (the remote-tools round-up, v2) |
| 24 | beagleterm vs claude code / codex cli (v2: comparison query; the head term went to `/`) | commercial | `/compare/agent-clis/` |
| 25 | beagleterm claude code setup (v2: branded how-to; the generic persistence query is row 5) | informational | `/guide/first-agent/` |
| 26 | beagleterm mcp server, let an AI agent control the terminal | informational | `/guide/agents/plugin/` |
| 27 | claude code hooks status | informational | `/guide/agents/hooks/` |
| 28 | claude code agent teams tmux panes | informational | `/guide/agents/teams/` |
| 29 | beaglectl commands | navigational | `/guide/reference/beaglectl/` |
| 30 | beagleterm mcp tools | navigational | `/guide/reference/mcp-tools/` |
| 31 | wsl ssh remote terminal sessions (connection kinds) | informational | `/guide/features/remoting/` |
| 32 | upload folder to ssh host drag and drop | informational | `/guide/features/file-transfer/` |
| 33 | run a long build in the background, terminal dock | informational | `/guide/features/background-and-dock/` |
| 34 | bash commands in powershell | informational | `/guide/features/bash/` |
| 35 | sort filter powershell output grid | informational | `/guide/features/live-output/` |
| 36 | pair phone with beagleterm (setup) | informational | `/guide/features/phone-access/` |
| 37 | beagleterm limitations | informational | `/guide/reference/limitations/` |
| 38 | beagleterm telemetry | informational | `/privacy/` |
| 39 | beagleterm smartscreen warning, beagleterm not connecting | informational | `/guide/troubleshooting/` |
| 40 | beagleterm release notes | navigational | `/changelog/` |
| 41 | how terminal session persistence works (v2) | informational | `/blog/how-beagleterm-keeps-terminals-alive/` |
| 42 | beagleterm architecture | informational | `/docs/architecture/session-server/` |
| 43 | beagleterm plugin development | informational | `/docs/plugins/development/` |

**Cannibalisation guards.** `/` owns the product query; `/use/keep-claude-code-running/` owns the
agent-persistence problem; `/guide/features/persistence/` owns the concept ("what survives"). The
phone article (`/use/claude-code-on-phone/`) compares approaches and links to
`/guide/features/phone-access/` for setup, as the launch plan says. `/use/tmux-for-windows/` (survey)
and `/compare/tmux-zellij/` (head-to-head) split by intent. `/download/` takes "download";
`/guide/install/` takes "install <OS>". Row 41 (article 2) takes the how-it-works query; row 14 keeps
the Windows-qualified "what survives" query, and `/docs/architecture/session-server/` (row 42) is the
contributor reference (processes, files, invariants) that links to article 2 for the narrative rather
than repeating its outline. v2 collision fixes: `/` owns both "terminal for AI agents" and "terminal for
claude code"; `/compare/agent-clis/` targets the comparison query and is retitled; `/guide/first-agent/`
takes a branded setup query and links to `/use/keep-claude-code-running/` for the generic one.
`/use/powershell-objects/` vs `/guide/features/live-output/` and `/use/claude-code-without-tmux/` vs
`/guide/agents/teams/` split by depth: the `/use/` page keeps the problem, one worked example and the
decision; the guide page owns the full lists and is linked from it (§5.2).

---

## 5 Per-page briefs

**Conventions.** **T** = title tag (50-60 chars, form `[Primary keyword] - [benefit] | BeagleTerm`;
drop the `| BeagleTerm` suffix when the keyword already names BeagleTerm; developer docs may drop the
benefit; never a version or channel). The build logs every title over 60 characters. **M** = meta description (150-160 chars). **H2** = outline in
order. **Media** = screenshots/videos with a shot note; every capture is a real product capture with
alt text, and every video has captions and a transcript. **Out** = internal links. **Src** = fact
sources (repo paths in `bt-public`; "LP" = `docs/marketing/launch-plan.md`). Every page opens with a
plain answer of about 50 words (LP, Site structure). Comparison pages follow the rules in §5.4. **Out**
lists obey the §2 link rule: "(from P1)" marks a link added when its target ships.

### 5.1 Marketing and conversion pages

**`/` landing** · REWRITE · P0 · audiences 1-3 · KW: terminal for AI agents (commercial); sec: keep
claude code running, persistent terminal WSL SSH.
- File: copy in `site/src/data/landing.mjs`; structure in `site/src/pages/index.astro` (add the Inbox
  section and `SoftwareApplication` JSON-LD per LP Schema.org: DeveloperApplication, "Windows 11,
  Linux", version from `release.mjs`, license, price 0, no ratings).
- T: `Terminal for AI agents that keeps running | BeagleTerm` · secondary KW: terminal for claude code
- M: `Close the window and your shells, builds and coding agents keep running on Windows, in WSL and over SSH. Agents ask you in one Inbox. Free and open source.`
- H2: (hero: pitch line, Download, How it compares, platform line "Windows 11 x64 · Linux x64 · macOS
  preview · Apache-2.0"; the CTA label and channel note come from `release.mjs`) · See it survive ·
  Close the window, keep the work · Agents ask, you answer · Your remote hosts, no setup for BeagleTerm
  (footnote → `/guide/features/remoting/`: the agent CLI must be on the host, and the framework-dependent
  payload needs .NET 10 there) · PowerShell objects as grids · Where it stands (channel from `release.mjs`, platforms,
  dated link to limitations) · Choose something else if… (links to `/compare/`) · Read more (the
  published `/use/` articles).
- Media: hero = the README survival take, 15-18 s, silent, captioned, cut from the `survival/` segments
  of the demo-video harness (LP Top 10, item 4); clip 2 = the `talk` agent clip; clip 3 = the
  unscripted "remote in one command" take (`/workspace user@host`, close, reopen, still running; LP
  item 5). Still: Inbox with one question card. Wire through `site/src/components/landing/DemoVideo.astro`
  (`demo.src` is `undefined` today).
- Out: `/download/`, `/use/keep-claude-code-running/`, `/use/tmux-for-windows/`, `/guide/inbox/`,
  `/guide/features/remoting/`, `/guide/features/live-output/`, `/guide/reference/limitations/`,
  `/compare/`; (from P1) `/use/claude-code-over-ssh/`, `/use/powershell-objects/`, `/blog/`.
- CTA: Download (label from `release.mjs`: "Download the beta" while the channel is beta).
- Src: `README.md`; LP Positioning; `site/src/content/docs/guide/features/agents-in-beagleterm.md`;
  `src/BeagleTerm.Frontend/src/lib/components/NoticeColumn.svelte`, `QuestionQueueDialog.svelte`.
- Remove from `landing.mjs`: the card "Built-in coding agents" (BeagleTerm hosts agents you bring; it
  has no model of its own, `compare/agent-clis.md`); retitle "Coding agents you bring".

**`/download/`** · NEW · P0 · installer · KW: beagleterm download (transactional).
- File: `site/src/content/docs/download.md` (Starlight content page, drafted). Release values from
  `site/src/data/release.mjs`: rename to `download.mdx` to import them, or keep `.md` and list it in
  `check-install-links.sh` `FILES` (§3). Beta and stable variants of the channel sentences (§3).
- T: `Download BeagleTerm for Windows and Linux x64 - free` (no macOS, no version; macOS is an H2 only)
- M: `Download BeagleTerm for Windows 11 or Linux x64, check the SHA256 sums, and get past the SmartScreen warning. Free and open source under Apache-2.0.`
- H2: Windows (Setup.exe, Portable.zip) · Linux x64 (archive, .NET 10 runtime, WebKitGTK 4.1) · macOS
  (preview: no archive in the current release) · beaglectl on its own · Verify the download (`SHA256SUMS`)
  · Why Windows warns (no Authenticode yet; the update feed is signed) · Next: install steps.
- Media: still of SmartScreen "More info → Run anyway".
- Out: `/guide/install/`, `/guide/first-session/`, `/changelog/`, `/guide/reference/auto-update/`,
  `/guide/troubleshooting/`.
- CTA: per-OS download buttons, then "Install steps".
- Src: `README.md` (Status), `site/src/content/docs/guide/install.md`, `scripts/check-install-links.sh`.
  winget: shown only when `release.mjs` records a listing (manifests are produced only for stable tags,
  `.github/workflows/release.yml` "winget manifests"; the package is not listed). NEEDS SOURCE: listing
  date. The current draft still has macOS in its title tag (§8, item 21).

**`/changelog/`** · NEW · P0 · all · KW: beagleterm release notes (navigational).
- File: `site/src/pages/changelog.astro`, built from the GitHub releases of
  `standardbeagle/beagle-term-releases` at build time (decision §10.4).
- T: `BeagleTerm changelog - release notes for every version`
- M (interim, while only tags exist): `Every BeagleTerm release, beta and stable, newest first, with its date and a link to its downloads and SHA256 checksums on GitHub.`
  Switch to "Read what changed in each release…" once release notes exist (§10.4).
- H2: one per release, newest first; each with date, channel (beta/stable), assets link.
- Media: none. Out: `/download/`, `/guide/reference/auto-update/`. CTA: Download the latest.
- Src: releases repo. NEEDS SOURCE: release notes for v1.2.0-beta.1 (no `CHANGELOG.md` exists). Until
  notes exist, publish the tag, date and release link only; never synthesize notes.

**`/privacy/`** · NEW · P0 · evaluator · KW: beagleterm telemetry (informational).
- File: `site/src/content/docs/privacy.md` (drafted; User guide topic, Help group).
- T: `BeagleTerm telemetry and privacy - what leaves your machine` (no brand suffix)
- M, two variants; neither claims to be a complete list:
  - (a) after §10.2(a) ships in a release: `What BeagleTerm sends over the network: an update check you can turn off, and the connections you start. Problem reports stay on your machine.`
  - (b) fallback, publish as soon as written: `What BeagleTerm sends over the network: an update check you can turn off, connections you start, and one open question about the hosted PowerShell SDK.`
  The draft's current M ("See exactly what…") is the blocked claim (§8, item 21).
- H2: Summary · No analytics in BeagleTerm's own code · The update check (45 s after launch, then
  every 6 h; `BEAGLE_UPDATE=off`) · Problem reports stay on your machine · The phone web host (your
  tailnet only) · Connections you start (SSH hosts, agent CLIs and their accounts) · The hosted
  PowerShell SDK, stated per version ("from vX the hosted SDK runs with `POWERSHELL_TELEMETRY_OPTOUT=1`;
  earlier releases do not set it") · This website (whatever §10.6 decides about site analytics).
- Media: none. Out: `/guide/reference/environment/`, `/guide/reference/problem-report/`,
  `/guide/features/phone-access/`, `/guide/reference/auto-update/`.
- Src: fact pack §Telemetry; `site/src/content/docs/guide/reference/auto-update.md`,
  `problem-report.md`, `phone-access.md`. **Blocked on §10.2**: the hosted PowerShell SDK pulls in
  `Microsoft.ApplicationInsights` and `POWERSHELL_TELEMETRY_OPTOUT` is not set anywhere in the repo
  (checked: no match in `bt-public` main). Do not publish "no telemetry" until that is settled. Setting
  the opt-out is a code change, so variant (a) waits for the **release that carries it**, not for the
  decision; variant (b) ships at P0.

**`/videos/`** · NEW · P2 · evaluator · KW: beagleterm demo.
- File: `site/src/pages/videos.astro`. T: `BeagleTerm demo videos - see sessions survive | BeagleTerm`
- M: `Watch BeagleTerm keep shells, builds and coding agents running after the window closes, on WSL and SSH, with a transcript for every demo. Pick a clip to play.`
- H2: one per video, with `VideoObject` schema and transcript. Src: LP "README video plan".
  NEEDS SOURCE: published video files and transcripts (the harness writes captions; none is published).

**`/blog/`** · NEW · P1 (ships with article 2) · evaluator · KW: (none; hub page).
- File: `site/src/pages/blog/index.astro` and `[...slug].astro` over a `blog` collection in
  `site/src/content.config.ts` (`site/src/content/blog/*.md`). Remove the `'/blog': '/'` entry from
  `site/redirects.mjs` in the PR that ships the index, or it shadows the index; until then it stays.
- T: `BeagleTerm blog - how persistent terminals and agents work`
- M: `Read how BeagleTerm keeps terminals and coding agents alive, how its agent Inbox works, and what it cannot do yet. Engineering notes and how-tos from the team.`
- Lists: article 1 (links to `/use/keep-claude-code-running/`), article 2 (canonical here), article 3
  (links to `/use/claude-code-on-phone/`, P1), and later articles from the LP backlog as they publish.
  `BlogPosting` schema on article 2. Articles 1 and 3 are not copied: their canonical is the `/use/` page.

**`/blog/how-beagleterm-keeps-terminals-alive/`** · NEW · P1 · evaluator, contributor · KW: persistent
terminal sessions. Publishes `docs/marketing/drafts/article-architecture-session-server.md` as drafted
(launch plan; do not redraft). T and M from its frontmatter, trimmed to length at publish:
- KW (v2): how terminal session persistence works.
- T: `How BeagleTerm keeps terminals alive after the window closes`
- M: `BeagleTerm runs every terminal in a session server, the way tmux does. See what that takes on Windows, WSL and SSH: a server-side screen and ownership split.`
- Out: `/guide/features/persistence/`, `/docs/architecture/session-server/`, `/download/`.

### 5.2 Use-case pages (`/use/`)

All are Starlight pages under `site/src/content/docs/use/`. Each ends with the same block: "Limits"
(Linux x64 hosts; port forwarding on SSH workspaces only; a reboot or daemon restart ends processes but
keeps the record) and a Download CTA.

**`/use/keep-claude-code-running/`** · NEW · P0 · audience 1 · KW: keep claude code running after closing
terminal. Publishes `docs/marketing/drafts/article-keep-claude-code-running.md` as drafted; its
frontmatter already names this URL as canonical (dev.to cross-post with `canonical_url`).
- T: `Keep Claude Code running after closing the terminal`
- M: `Keep Claude Code alive when the terminal window closes: tmux on the host, or a terminal whose sessions live in a server. Steps for WSL and SSH, with limits.`
- Media: the survival take from `/`; still of the Detached list. Out: `/guide/features/remoting/`,
  `/use/tmux-for-windows/`, `/guide/first-agent/`, `/download/`; (from P1) `/use/claude-code-wsl/`,
  `/use/claude-code-over-ssh/` replace the remoting link in the WSL and SSH steps.
- Src: the draft; `README.md`.

**`/use/claude-code-on-phone/`** · NEW · P1 (launch week, LP; was P0 in the v1 map and P1 in v1 §9) · audiences 1-2 · KW: claude code on phone. Publishes
`docs/marketing/drafts/article-agent-inbox-phone.md` as drafted. Its frontmatter says "blog
(canonical)"; the LP keyword map puts it here, so the canonical is this URL and `/blog/` links to it
(deviation inside the launch plan, resolved toward the keyword map).
- T: `Claude Code on your phone - answer agents | BeagleTerm`
- M: `Collect every coding agent's questions and permission prompts in one Inbox, then answer them from your phone over your tailnet, not the public internet.`
- Media: phone Inbox screenshot; Settings → Remote access pairing (QR blurred). Out:
  `/guide/features/phone-access/`, `/guide/inbox/`; `/compare/claude-code-remote-control/` only if it
  ships in the same batch (§10.5).
- Src: the draft; `site/src/content/docs/guide/features/phone-access.md`.

**`/use/tmux-for-windows/`** · NEW · P0 · audience 1 · KW: tmux for windows. LP article 4 (not drafted).
- T: `tmux for Windows - what actually works today | BeagleTerm`
- M: `Compare the ways to get tmux-style persistent sessions on Windows: tmux inside WSL, Zellij on Windows, and BeagleTerm. See when to pick each one and its limits.`
- H2: The short answer · tmux inside WSL · Zellij on Windows · A terminal with a session server
  (BeagleTerm) · Using tmux inside BeagleTerm (`/ssh` then attach; built-in tmux answers for agent
  teams) · Which to choose · Sources (dated).
- Media: none required; optional side-by-side diagram. Out: `/compare/tmux-zellij/`,
  `/guide/features/persistence/`, `/guide/reference/beaglectl/` (the `tmux` verb); (from P1)
  `/guide/agents/teams/`. "Which to choose" stays a short table that links to `/compare/tmux-zellij/`
  for the detail.
- Src: `site/src/content/docs/guide/compare/multiplexers.md`; fact pack addendum (built-in tmux
  commands; `tools/beaglectl/agent-plugin/beagleterm/skills/beagleterm-agent-teams/SKILL.md`).
  NEEDS SOURCE: dated upstream check of Zellij's Windows support (LP Positioning says "Zellij added
  Windows and a browser client in 2026"; cite its release notes).

**`/use/claude-code-over-ssh/`** · NEW · P1 · audience 3 · KW: claude code over ssh. LP article 5.
- T: `Claude Code over SSH - with automatic port forwarding`
- M: `Run Claude Code on a remote Linux box from your desktop. BeagleTerm deploys its session server over SSH, forwards new dev-server ports and takes dropped files.`
- H2: What you need (Linux x64 host, the CLI installed there) · Open the host with `/workspace` · Start
  `claude` or `/claude` · Forward the dev server · Drop files onto the host · Close the window and come
  back · Limits.
- Media: the "remote in one command" take; Ports drawer with one pending port. Out:
  `/guide/features/remoting/`, `/guide/features/port-forwarding/`, `/guide/features/file-transfer/`.
- Src: `site/src/content/docs/guide/features/{remoting,port-forwarding,file-transfer,coding-agents}.md`.

**`/use/claude-code-wsl/`** · NEW · P1 · audience 1 · KW: claude code wsl. LP article 6.
- T: `Claude Code in WSL - without the tmux setup | BeagleTerm`
- M: `Run Claude Code inside a WSL distro and keep it running after you close the window. BeagleTerm deploys its own session server into the distro. Follow the steps.`
- H2: Open a distro with `/wsl` · What gets installed in the distro · Install the CLI where the
  session runs (the daemon's `PATH` is not your `~/.bashrc` `PATH`) · Start the agent · Close and
  reopen · Ports (WSL shares localhost) · Limits.
- Media: `/wsl` first connect, then a reopened running agent. Out: `/guide/features/remoting/`,
  `/guide/first-agent/`. Src: `remoting.md`, `coding-agents.md`, `port-forwarding.md` (guide).

**`/use/parallel-coding-agents/`** · NEW · P1 · audience 2 · KW: parallel claude code agents.
- T: `Run parallel Claude Code agents - see who needs you`
- M: `Run several coding agents side by side and see at a glance which one is working, stalled or waiting on you. Answer each from one Inbox. Learn the workflow here.`
- H2: Start agents in tiles or desktops · Five states, ordered by what they ask of you · One Inbox for
  every question · Agent teams as real tiles · Messages between agents · Queue more work (backlog).
- Media: four agent tiles with dock rings in different states. Out: `/guide/inbox/`,
  `/guide/agents/teams/`, `/guide/features/background-and-dock/`, `/blog/`.
- Src: `guide/features/background-and-dock.md`, `agents-in-beagleterm.md`, `docs/features/process-messaging.md`,
  agent-plugin skills `beagleterm-agent-teams`, `beagleterm-backlog`. NEEDS SOURCE: backlog user
  surface beyond the MCP tool names (only `docs/design/backlog` describes it).

**`/use/powershell-objects/`** · NEW · P1 · audience 4 · KW: powershell object output terminal. LP article 7.
- T: `PowerShell object output as grids you can sort | BeagleTerm`
- M: `Turn PowerShell output into grids you can sort, filter and group inline, then reuse the selection as $sel. Bash syntax works on the same prompt. See it working.`
- H2 (v2, problem-shaped; the full interaction list lives on `/guide/features/live-output/`): Why text
  output loses the objects · One worked example (`Get-Process`: filter, group, reuse as `$sel`) · Bash
  syntax on the same prompt · When a plain terminal is enough · Limits.
- Media: a `Get-Process` grid filtered and grouped (GIF). Out: `/guide/features/live-output/`,
  `/guide/features/bash/`. Src: `src/BeagleTerm.Frontend/src/lib/components/object-grid/grid-view.ts`
  (filter, sort, group), `ObjectTable.svelte` (`$sel`), `guide/features/live-output.mdx`, `bash.md`.
  NEEDS SOURCE: "Pipeline X-ray" and "any command as a form" (named in the LP backlog; `forms/CommandForm.svelte`
  exists, but no user doc) before they are mentioned.

**`/use/claude-code-without-tmux/`** · NEW · P2 · audiences 1-2 · KW: tmux for claude code. LP article 8.
- T: `Claude Code agent teams without tmux setup | BeagleTerm`
- M: `Claude Code agent teams expect tmux. BeagleTerm terminals answer split-window, send-keys and capture-pane, so each teammate opens as a real tile. See how.`
- H2 (v2; the supported-command list lives on `/guide/agents/teams/`): What agent teams need from tmux
  · One worked example (a team of three opening as tiles) · Panes become tiles, windows become
  desktops · When real tmux is still the better choice.
- Out: `/guide/agents/teams/`, `/use/parallel-coding-agents/`. Src: fact pack addendum; agent-teams
  `SKILL.md`. NEEDS SOURCE: the unsupported-command list.

`/use/` index (**P0**, v2; drafted at `use/index.md`; one card per *shipped* page): T `BeagleTerm use cases - coding agents, SSH, WSL and phone` · M `Find the BeagleTerm setup for your problem: keep Claude Code running, run it over SSH or in WSL, answer it from a phone, or run agents in parallel. Pick one.` One card per page above. Until the P1 pages ship, T and M name only shipped topics: T `BeagleTerm use cases - coding agents and tmux on Windows`, M `Find the BeagleTerm setup for your problem: keep Claude Code running after the window closes, or get tmux-style sessions on Windows. Pick one.`

### 5.3 User guide (`/guide/`)

**`/guide/` overview** · REWRITE · P0. File `site/src/content/docs/guide/index.mdx`. Drop the splash
template (it duplicates `/`); make it a "Start here" index: what the guide covers, the three
behaviours (persistence, remoting, agents), a card per sidebar group.
- T: `BeagleTerm user guide - start here and find a page` (docs form) · M `Find your way around the BeagleTerm guide: install it, run a first session, start an agent, connect WSL and SSH hosts, and look up beaglectl and MCP tools.`
- Fix "Where it stands" (§8, item 2).

**`/guide/install/`** · REWRITE · P0 · installer · KW: install beagleterm (transactional); sec: beagleterm
linux, beaglectl install.
- T: `Install BeagleTerm on Windows 11 and Linux - step by step` (no macOS, no version)
- M: `Install BeagleTerm on Windows 11 with the self-updating installer, or unpack the Linux x64 archive. Covers beaglectl and optional pieces. Then verify a session.`
- H2: Requirements · Windows (Setup.exe or Portable) · Linux · macOS (preview) · beaglectl on its own ·
  Optional pieces (agent plugin, web host, beaglectl) · Verify (`Get-Location`) · Build from source
  (one line → `/docs/contributing/`).
- Media: SmartScreen still; first-window still. Out: `/guide/first-session/`,
  `/guide/reference/auto-update/`, `/guide/agents/plugin/`, `/guide/features/phone-access/`,
  `/guide/troubleshooting/`; "Build from source" links `CONTRIBUTING.md` on GitHub until
  `/docs/contributing/` ships (P1). CTA: Run your first session.
- Src: `site/src/content/docs/guide/install.md`, `README.md`. Changes: release tag from `release.mjs`;
  move winget behind "not listed yet"; state that the web host ships in the Linux package too
  (`scripts/build.sh` publishes `beagle-web` per RID unless `BEAGLE_NO_WEB=1`); channel sentences in both
  variants (§3).

**`/guide/first-session/` (Quick start)** · REWRITE · P0 · new user · KW: beagleterm quick start.
- T: `Quick start - your first session that survives | BeagleTerm`
- M: `Run a command, open a WSL or SSH host, then close the window and watch your work come back. Three steps and a few minutes. Then start your first coding agent.`
- H2: Run a command (objects, not text) · Open a remote host · Close the window and come back · Detach
  one tab (Ctrl+W) and reattach it · Next steps.
- Media: GIF `ls -la | Select-Object -First 5` → grid; still of the Detached list. Out:
  `/guide/features/bash/`, `/guide/features/remoting/`, `/guide/features/persistence/`, `/guide/first-agent/`.
- CTA: Start your first agent. Src: `guide/first-session.md`; fold in any verified part of
  `docs/getting-started/quick-start.md`.

**`/guide/first-agent/`** · NEW · P0 · audiences 1-2 · KW (v2): beagleterm claude code setup.
- T: `Set up Claude Code in BeagleTerm - your first agent`
- M: `Start Claude Code, GitHub Copilot or an ACP agent as a chat the session server owns, answer its permission prompt, and reload without losing it. Try it now.`
- H2: Before you start (the CLI and its account on the machine that runs the session; daemon `PATH`) ·
  `/claude`, `/pilot`, `/acp` · Or run the CLI at a prompt (it is recognised) · Answer a permission
  prompt from the dock or Inbox · Reload and watch it survive · Give the agent BeagleTerm's tools.
- Media: chat window with a permission prompt; dock card at `needs-input`. Out:
  `/guide/features/coding-agents/`, `/guide/inbox/`, `/guide/agents/plugin/`,
  `/use/keep-claude-code-running/` (for the generic "keep it running" question),
  `/guide/features/phone-access/`; (from P1) `/use/claude-code-on-phone/`.
- CTA: Install the agent plugin. Src: `guide/features/coding-agents.md`, `persistence.md`.

**`/guide/inbox/`** · NEW · P0 · audience 2 · KW: claude code notifications when it needs input.
- T: `Claude Code notifications when it needs input | BeagleTerm`
- M: `Get told the moment a coding agent needs you: its ring turns needs-input, the tab lights up, a system notification fires, and the question waits in the Inbox.`
- H2: The five states and their order · Where attention shows (dock, tab, OS notification, Inbox) ·
  Questions as cards and interviews · Answer once, cleared everywhere · When attention clears (when you
  look) · Make any CLI report its state (→ `/guide/features/coding-agents/` until hooks ships).
- Media: Inbox column with a question card; dock with one `needs-input` card. Out:
  `/guide/features/agents-in-beagleterm/`, `/guide/features/coding-agents/`,
  `/guide/features/phone-access/`; (from P1) `/guide/agents/hooks/`, `/use/claude-code-on-phone/`.
- Src: `guide/features/background-and-dock.md` (states, attention), `agents-in-beagleterm.md`;
  `src/BeagleTerm.Frontend/src/lib/components/NoticeColumn.svelte`, `QuestionQueueDialog.svelte`,
  `posts/PostCard.svelte`. NEEDS SOURCE: "answer once, cleared everywhere" (LP article 3 outline) — cite
  the code that clears an item on every client before stating it.

**`/guide/features/persistence/`** · REWRITE · P0 · evaluator, daily user · KW: persistent terminal
sessions windows.
- T: `Persistent terminal sessions on Windows - what survives`
- M: `Learn what survives closing the window, a reload and a session-server restart, and what does not. Sessions, agent chats, layout and history live on the server.`
- H2: The tmux model · Close a tab vs shut a desktop down · What a reattach shows (81 bytes / 31 KB) ·
  When the session server restarts · Transcripts (nothing deleted by age; 8 MB live file + archive) ·
  What does not persist.
- Media: diagram window ↔ session server ↔ WSL/SSH daemons; still of an interruption with Restart.
  Out: `/guide/features/remoting/`, `/guide/reference/environment/`, `/compare/tmux-zellij/`; (from P1)
  `/blog/how-beagleterm-keeps-terminals-alive/`.
- Src: `guide/features/persistence.md`, `guide/reference/environment.md` (`BEAGLE_TRANSCRIPT_FILE_BYTES`),
  fact pack Known errors.

**`/guide/features/live-output/`** · REWRITE · P0 · audience 4 · KW: sort filter powershell output grid.
- T: `Live output - sort, filter and group grids | BeagleTerm`
- M: `See which commands render as interactive grids and git panels, sort, filter and group rows inline, and reuse your selection as $sel. Actions stay on their host.`
- H2: Objects, not text · Sort, filter and group · `$sel` · Row actions · Live process list · Git
  panels · Read-only SQLite browser · Limits.
- Media: real grid capture replacing the `LiveTable.astro` stand-in (or keep it labelled as sample
  data). Owns the full interaction list (v2). Out: `/guide/features/bash/`,
  `/guide/features/file-transfer/`, `/docs/features/git-integration/`; (from P1) `/use/powershell-objects/`.
- Src: `guide/features/live-output.mdx`, `object-grid/grid-view.ts`, `ObjectTable.svelte`.

**`/guide/features/coding-agents/`** · REWRITE · P0 · evaluator, daily user · KW: claude code copilot acp
chats.
- T: `Coding agents - Claude Code, Copilot, ACP | BeagleTerm`
- M: `Run Claude Code, GitHub Copilot and ACP agents as chats the session server owns. They survive a reload, raise attention when they need you, and can resume.`
- H2: Start a chat · What the session server owns · Agent CLIs at a shell prompt are recognised ·
  Restart and Resume · What BeagleTerm does not provide (no model, bring your account) · Scripting the
  app.
- Media: one chat window. Out: `/guide/first-agent/`, `/guide/agents/plugin/`, `/compare/agent-clis/`;
  (from P1) `/guide/agents/hooks/` (the hook commands stay summarised here until then). Src: `guide/features/coding-agents.md`; fold verified parts of
  `docs/features/ai-integration.md` (its Claude+Copilot-only framing is stale; add `/acp`).
- Move "The agent plugin" section to `/guide/agents/plugin/` and leave a pointer.

**`/guide/agents/plugin/`** · NEW · P0 · agent author · KW: beagleterm mcp server.
- T: `BeagleTerm MCP server - let agents drive terminals`
- M: `Give Claude Code, Codex, opencode, Gemini or Copilot BeagleTerm's skills and MCP server, so agents read terminals, split panes and ask you questions. Set it up.`
- H2: Inside a BeagleTerm terminal (nothing to install) · Claude Code elsewhere (marketplace) · Offline
  (`beaglectl plugin install`) · Other CLIs (`beaglectl agents setup --agent ...`, `--dry-run`) · Any
  MCP client (`claude mcp add beagleterm -- beaglectl mcp`) · The 15 skills · Holding and `force` ·
  Turn it off (`BEAGLE_AGENT_PLUGIN=off`).
- Media: `beaglectl agents setup --dry-run` output (text). Out: `/guide/reference/mcp-tools/`,
  `/guide/reference/beaglectl/`; (from P1) `/guide/agents/teams/`.
- Src: `guide/features/coding-agents.md` (plugin section), `background-and-dock.md` (MCP section),
  `tools/beaglectl/agent-plugin/beagleterm/` (`.mcp.json`, `skills/`).

**`/guide/agents/hooks/`** · NEW · P1 · daily user · KW: claude code hooks status.
- T: `Claude Code hooks - report needs-input | BeagleTerm`
- M: `Make Claude Code, Codex or Gemini report working, needs-input and idle to BeagleTerm with one command, or emit an OSC sequence from any program. Preview first.`
- H2: Automatic detection (which CLIs, which hosts) · `hooks print` / `hooks install` (`--dry-run`,
  backup) · `beaglectl activity report` · OSC sequences (table) · Precedence.
- Out: `/guide/inbox/`, `/guide/features/background-and-dock/`, `/docs/guides/ai-cli-hooks/` (full
  spec), `/docs/features/program-status/`. Src: `coding-agents.md`, `background-and-dock.md` (OSC
  table), `docs/guides/ai-cli-hooks.md`.

**`/guide/agents/teams/`** · NEW · P1 · audience 2, agent author · KW: claude code agent teams tmux panes.
- T: `Agent teams - teammates open as tiles | BeagleTerm`
- M: `Spawn agent teammates into panes and watch each as a tile in the BeagleTerm window. The built-in tmux answers split-window and send-keys. Learn the rules here.`
- H2 (owns the full command list, v2): `TMUX` is set · Supported tmux commands · Panes → tiles, windows → desktops · Messaging teammates
  (mailbox, not typing) · Templates · Unsupported.
- Out: `/use/claude-code-without-tmux/`, `/guide/reference/mcp-tools/`, `/docs/guides/agent-templates/`,
  `/docs/guides/deliver-to-agent/`. Src: agent-teams `SKILL.md`, `beagleterm-messaging` `SKILL.md`,
  `docs/features/process-messaging.md`.

**`/guide/features/agents-in-beagleterm/`** · KEEP · P1. Already current (added in the migration). T
`Agents in BeagleTerm - questions, notices and panels` (v2: was 62 characters) · M `See what a coding agent in a BeagleTerm terminal can show you: option cards, interviews, notices, panels and browser pages, and how to answer each one in place.` Add links to `/guide/inbox/` and `/guide/agents/plugin/`.

**`/guide/features/remoting/`** · REWRITE · P1 · daily user · KW: WSL and SSH remote terminal sessions.
- T: `Remote terminal sessions on WSL and SSH hosts | BeagleTerm`
- M: `Open WSL distros and SSH hosts as persistent sessions. BeagleTerm deploys its session server to the host for you. Compare the connection kinds and pick one.`
- H2: Connection kinds (`/wsl`, `/workspace`, `/ssh`, `/docker`, `/doctor`) · What gets deployed
  (framework-dependent vs self-contained) · SSH details · When the app updates ("Replace now") ·
  A second instance. Src: `guide/features/remoting.md`, `docs/features/session-server-deployment.md`.

**`/guide/features/port-forwarding/`** · KEEP · P1 · audience 3 · KW: ssh automatic port forwarding
terminal. T `Automatic SSH port forwarding to localhost | BeagleTerm` · M `Forward a dev server on an SSH host to your browser without typing a tunnel command. BeagleTerm detects new listening ports and offers each one. See the limits.` Media: Ports drawer, one pending port. Src: `port-forwarding.md`.

**`/guide/features/file-transfer/`** · KEEP · P1 · KW: upload folder to ssh host drag and drop.
T `Upload files to WSL and SSH hosts by drag and drop` · M `Drop files and folders on a listing or the terminal to upload them to a WSL or SSH host, then view or edit remote files in place. Learn how, and the limits.` Merge `docs/features/remote-files.md`. Media: drop with progress.

**`/guide/features/background-and-dock/`** · REWRITE · P1 · daily user · KW: terminal dock background
work. T `Background work and the dock - jobs that outlive you` · M `Park long-running terminals in the dock and read their state at a glance, then start builds that keep running with the window closed and wait on them. See how.` H2: The dock · Attention (→ Inbox) · Work that outlives the
window (`op start/list/wait/cancel`, exit codes) · Driving terminals from a script (`term`) · Reporting
state (→ hooks). Move the MCP section to `/guide/agents/plugin/`. Merge `docs/features/background-jobs.md`.

**`/guide/features/bash/`** · KEEP · P2 · KW: bash commands in powershell. T `Bash commands in PowerShell - one prompt | BeagleTerm` · M `Type bash or PowerShell on the same prompt on Windows, WSL and SSH hosts. Each line is tried as bash first through PsBash, then PowerShell. See where it stops.` Src: `bash.md`.

**`/guide/features/secrets/`** · NEW · P1 · agent author · KW: api keys for coding agents. T `Secrets - API keys agents use without seeing | BeagleTerm` · M `Store API keys in BeagleTerm and run commands with them on the hosts they are allowed on. Agents never see the values. Back them up with a recovery key.` H2: Store a secret · Run with secrets (`beaglectl secret ...`) · What agents see ·
Backup, recovery key and restore. Src: `docs/features/secrets-backup.md`, skill `beagleterm-secrets`.
NEEDS SOURCE: exact `secret run` syntax (only `secret list` is in the usage list; the skill names
`list`, `has`, `run`). Update the link in `docs/design/secrets/SPEC.md`.

**`/guide/features/phone-access/`** · KEEP · P1 · KW: pair phone with beagleterm. T `Phone access - answer agents over Tailscale | BeagleTerm` · M `Pair a phone over your tailnet to answer agent questions, approve prompts and watch terminals. Choose what each device may do, and revoke it at once. Set it up.` Add "What leaves your machine" → `/privacy/`. NEEDS SOURCE: what `agy` is (used in the
Start agents permission row) or say "supported agent CLIs".

**`/guide/reference/beaglectl/`** · NEW · P0 · agent author · KW: beaglectl commands.
- T: `beaglectl commands - reference and exit codes | BeagleTerm`
- M: `Look up every beaglectl command for terminals, operations, desktops, messages, fleet, secrets and the web host, with --host and exit codes. Find yours fast.`
- H2: Where it is installed and how it finds the server · `--host` · one H2 per family (term, op,
  desktop/dock, activity/hooks, msg/ask/notice/interview/surface/widget, agents/plugin/skill/mcp, web,
  fleet/provenance/backlog, secret, the rest) · Exit codes. One anchor per verb (LP Docs SEO).
- Src (v2): at P0 the page is hand-written (drafted, `reference/beaglectl.md`) from the usage text in
  `tools/beaglectl/main.go` **and** its `commandNames` list (every verb it dispatches). The usage text is
  not complete: `msg` is dispatched (`{name: "msg", run: cmdMsg}`) but has no usage line, so the msg
  family comes from `beagleterm-messaging` `SKILL.md` and `cmdMsg`. (`web start|stop|status` and
  `secret list|has|run` are in the usage text today.) P1 engineering task, owner to name: a check that
  fails the site build when a `commandNames` verb has no H2/anchor on this page, and a usage line for
  `msg`. Also `background-and-dock.md`, `phone-access.md`. NEEDS SOURCE: per-command flags beyond the
  usage text.

**`/guide/reference/mcp-tools/`** · NEW · P0 · agent author · KW: beagleterm mcp tools.
- T: `BeagleTerm MCP tools - every tool for agents, by group`
- M: `Look up every tool the beaglectl mcp server gives a coding agent: terminals, operations, messages, notices, surfaces, desktops and fleet. Browse by group.`
- H2: Register the server · one H2 per family (terminal_*, operation_* + run_command, message_*,
  notice_*, interview_*, surface_*/widget_*, desktop_*, events_*, backlog_*, fleet_*, the rest) ·
  Holding and `force` · The `host` argument.
- Src: hand-written at P0 (drafted) from the fact pack MCP list and the tool schemas in `tools/beaglectl`;
  generating it from the schemas at build is a P1 engineering task with an owner.

**`/guide/reference/limitations/`** · REWRITE · P0 · evaluator · KW: beagleterm limitations.
- T: `BeagleTerm limitations - what it does not do today`
- M: `Read what BeagleTerm does not do today, from platforms and file transfer to the terminal emulator and updates, before you depend on it. Reviewed every release.`
- H2: Platforms (client vs host matrix) · Files and ports · Persistence · Interface · Terminal emulator ·
  Distribution · Last reviewed (date + release). Corrections in §8, items 2-5.
- Src: `guide/reference/limitations.md`, `README.md`, fact pack.

**`/guide/reference/slash-commands/`** · NEW · P1 · daily user · KW: beagleterm slash commands. T
`BeagleTerm slash commands - /wsl, /claude and more` · M `Look up every BeagleTerm slash command: open hosts, start agents, move and view files, browse databases, diagnose connections, report problems. One line each.` One anchor per command. Src: fact pack addendum list (/wsl /workspace /ssh
/docker /doctor /claude /pilot /acp /ai /browser /view /edit /db /upload /download /sync /report
/sessions /rename /kill /fg /bg /detach /attach /await /tile /help) from the frontend. NEEDS SOURCE:
`/x` (used in the guide but not in that list) and one-line behaviour for `/ai`, `/await`, `/tile`.

**`/guide/reference/configuration/`** · NEW · P1 · KW: beagleterm settings. T `BeagleTerm configuration - settings and project files` · M `Configure BeagleTerm with app settings, per-repository .beagleterm/*.kdl files and ~/.psbashrc. See where each setting lives and which host reads it. Find one.` Src: `docs/getting-started/configuration.md` (verify), links `/docs/features/project-config/`.
NEEDS SOURCE: current settings key list.

**`/guide/reference/environment/`** · KEEP · P1. T `Environment variables for BeagleTerm and beaglectl`
· M `Look up every environment variable that BeagleTerm, its session server and beaglectl read, from BEAGLE_UPDATE to BEAGLETERM_INSTANCE, with defaults and effects.` Add `BEAGLE_AGENT_PLUGIN`,
`BEAGLE_WEB`, `BEAGLECTL_VERSION`, `BEAGLECTL_INSTALL_DIR`, `BEAGLE_NO_WEB` (build), `BEAGLE_*_DIR`.

**`/guide/reference/paths/`** · NEW · P1 · KW: beagleterm file locations. T `BeagleTerm paths - where data, logs and sockets live` · M `Find where BeagleTerm keeps its data, logs, sockets and transcripts on each host, how named instances change them, and how to move one. Run beaglectl paths.` Src: AGENTS.md "Every location has one owner" (`BeagleTermPaths`, `paths.conf`,
`BEAGLE_*_DIR`), `beaglectl paths`, `BeagleTerm.SessionServer --paths`. NEEDS SOURCE: a captured
`beaglectl paths` output per OS.

**`/guide/reference/auto-update/`** · KEEP · P1. T `Auto-update - how BeagleTerm updates itself safely` · M
`Learn how BeagleTerm checks for, verifies and applies updates, which channel an install follows, and
how to turn update checks off. Read this before you update.` Move "Publishing a release" to
`docs/auto-update.md`.

**`/guide/reference/problem-report/`** · KEEP · P2. T `Problem report - save a redacted report | BeagleTerm` · M `Build a redacted report of what went wrong, read every line in the preview, and save it as a file on your machine. Nothing is uploaded. Attach it to an issue.`

**`/guide/faq/`** · NEW · P1 (drafted; publish when the questions come from real threads). T `BeagleTerm FAQ - platforms, license, agents, privacy` · M `Get short answers about BeagleTerm: supported platforms, release channels, the Apache-2.0 license, what survives a restart, whether it has a model, and what it sends.` Questions only from real Discussions or
launch threads (LP Schema.org: `FAQPage` only for asked questions); seed with: Which platforms? Is there
a stable release? Is it open source? Does it replace tmux? Does it include an AI model? Why does
SmartScreen warn? Does it send telemetry? Do I need the window open?

**`/guide/troubleshooting/`** · NEW · **P0** (v2; drafted; `/download/` and `/guide/install/` link it). T `Troubleshooting BeagleTerm - fix common install problems` · M `Fix common BeagleTerm problems: SmartScreen and Gatekeeper, dotnet not on PATH, agent CLIs not found, hosts that will not connect, and Replace now. Report it.` H2: SmartScreen · macOS
quarantine · `dotnet` not on `PATH` (Linux/macOS) · Agent CLI not found (daemon `PATH`) · `/doctor` ·
"Another deploy is in progress" · "Replace now" · Save a problem report. Quote error text verbatim (LP
Docs SEO). Src: `install.md`, `coding-agents.md`, `remoting.md`, AGENTS.md (deploy lock message).

### 5.4 Comparison pages (`/compare/`)

**Rules for every page (launch plan):** a "Choose X instead if…" box near the top (if it cannot be
filled honestly, the page does not ship); "Last verified" date, version compared, and a source link for
every competitor claim; BeagleTerm's own limits in the same table; an "Edit this page" link and a
comparison-correction issue template; quarterly re-check (Warp monthly). The 2026-11-06 research in the
current pages is a starting point and must be refreshed before launch. Say "not documented" rather
than "absent". Use one shared `ResearchNote` component for date/version/sources.

| Page | P | T | M | Must answer | Src / NEEDS SOURCE |
|---|---|---|---|---|---|
| `/compare/` | P0 | `How BeagleTerm compares - terminals, tmux and agents` | `Decide whether BeagleTerm fits your workflow. See what it does differently from terminals, multiplexers and agent tools, and where they are the better choice.` | short version table; where BeagleTerm is weaker (corrected, §8); how research is done | `compare/index.md` (moved from `guide/compare/overview.md`, redrafted); LP "Where competitors are stronger" |
| `/compare/tmux-zellij/` | P0 | `BeagleTerm vs tmux and Zellij - sessions on Windows` (v2: head-to-head first, so it does not read like `/use/tmux-for-windows/`) | `Compare BeagleTerm with tmux and Zellij for keeping sessions alive: what survives, what you install on the host, and when tmux or Zellij is the better pick.` | survives; host setup; Windows; using tmux inside BeagleTerm; built-in tmux for agent teams | `multiplexers.md` (its tmux/Zellij rows move here in this PR); NEEDS SOURCE: dated Zellij facts for the version compared (`multiplexers.md` cites 0.45; the draft mixes 0.44 and 0.45, §8 item 21) |
| `/compare/warp/` | P0 | `Warp alternative, open source - BeagleTerm vs Warp` | `Compare BeagleTerm and Warp on licensing, remote hosts, persistence and coding agents, with dated sources. See where Warp is the better fit and decide on facts.` | license; account; Windows; SSH companion; agents (Oz); persistence | `terminals.md` row; LP table; NEEDS SOURCE: dated Warp facts (re-verify monthly) |
| `/compare/claude-code-remote-control/` | P1 | `Claude Code Remote Control alternative \| BeagleTerm` | `Compare BeagleTerm's phone Inbox with Claude Code desktop and Remote Control: plans, sessions per instance, Tailscale, other agents. See when each one fits.` | first-party worktree per session; paid plan; one remote session per instance; phone without Tailscale | LP table; NEEDS SOURCE: Anthropic docs, dated |
| `/compare/windows-terminal/` | P1 | `Windows Terminal alternative with persistent sessions` | `Compare BeagleTerm with Windows Terminal: sessions that outlive the window, WSL and SSH session servers, agents and grids. See when Windows Terminal is enough.` | sessions end with the window vs not; signing and package managers (WT wins) | `terminals.md`; NEEDS SOURCE: dated WT version |
| `/compare/conductor-claude-squad/` | P1 | `Conductor and Claude Squad alternative for Windows` | `Compare BeagleTerm with Conductor and Claude Squad for running parallel coding agents: platforms, git worktrees, review flow and persistence. Pick with facts.` | worktree and PR review flow (they win); Conductor Mac-only | LP table; NEEDS SOURCE: dated upstream docs |
| `/compare/herdr/` | P2 | `herdr vs BeagleTerm - persistent terminals compared` (v2) | `Compare BeagleTerm with herdr on terminals that outlive the window and on upgrading the server under them. See what each does today, with dated sources.` | credit herdr (`hc update`) for shipping live daemon upgrade first | LP; NEEDS SOURCE for BeagleTerm's side: the code exists (`src/BeagleTerm/Pty/Transport/AutoLiveUpgrade.cs`, `StagedDeploy.cs`; PR #158) but no user doc or release note says which release ships it or on which platforms. The page states no BeagleTerm upgrade claim until one does (§8 item 22) |
| `/compare/wave/` | P2 | `Wave Terminal vs BeagleTerm - durable sessions compared` | `Compare Wave Terminal's durable SSH sessions and wsh file access with BeagleTerm's session server on Windows, WSL and SSH. See where Wave fits better. Decide.` | `term:durable` off by default; `wsh file` downloads | `terminals.md`; refresh |
| `/compare/wezterm/` | P2 | `WezTerm vs BeagleTerm - multiplexing and persistence` | `Compare WezTerm's unix, SSH and TLS multiplexer domains with BeagleTerm's session server on persistence, remote hosts and platforms. See where WezTerm wins.` | mux domains; release cadence; platforms | `terminals.md`; refresh |
| `/compare/terminals/` | P0 move, P1 refresh | `BeagleTerm vs Ghostty, kitty and other terminal apps` | `Compare BeagleTerm with Ghostty, kitty, Alacritty, Tabby, iTerm2 and Hyper on persistence, remoting and file transfer, and see what each does better. Read on.` | round-up | `terminals.md`. A row (Warp, WT, Wave, WezTerm) leaves only in the PR that ships its own page; it then becomes a one-line link. The Warp row leaves at P0 with `/compare/warp/` |
| `/compare/multiplexers/` | P0 move, P1 refresh | `Mosh alternative on Windows - remote tools compared` | `Compare BeagleTerm with mosh, Eternal Terminal, VS Code Remote-SSH and Termius on what survives, host setup, ports and files. See which remote tool fits you.` | not mosh (no UDP roaming); SFTP (Termius wins); top line links `/compare/tmux-zellij/` | `multiplexers.md` (v2: replaces the planned `remote-tools/` page; keeps its URL) |
| `/compare/shells/` | P0 move, P2 refresh | `BeagleTerm and shells - PowerShell, Nushell and fish` | `See how BeagleTerm's PowerShell-plus-bash prompt compares with Nushell, fish and plain PowerShell, and how to run any of them in a terminal tile. Read on.` | not a shell | `shells.md` |
| `/compare/agent-clis/` | P0 | `BeagleTerm vs Claude Code, Codex CLI and Gemini CLI` (v2; "a host, not an agent" opens the page) | `See what BeagleTerm adds around Claude Code, Codex CLI and Gemini CLI: chats that survive, one Inbox, remote runs and an MCP server. It is a host, not an agent.` | fix "No MCP server" | `agent-clis.md` |

Media for comparison pages: none required. Out: each page links `/compare/`, `/download/`,
`/guide/reference/limitations/`, and its matching `/use/` page once that page has shipped.

### 5.5 Developer docs (`/docs/`)

All developer pages keep their file and URL; briefs here are for the ones that change. Title rule:
`<page H1> | BeagleTerm docs`; meta = first paragraph (already filled by `plugins/repo-docs-meta.mjs`).
**Clamping (v2):** many H1s alone pass 60 characters (e.g. "Surfaces: programs show things beside
their terminal, and the user answers") and first paragraphs pass 160. So: a frontmatter `title` /
`description` in the `docs/` file overrides the generated pair; `repo-docs-meta.mjs` cuts a generated
meta to 160 characters at a sentence (else word) boundary; and the build logs every title over 60
characters so the overrides can be written page by page, longest-traffic first.
CTA on each: Edit this page + Contributing. Every page that moved to the guide is retired (§6).

**`/docs/` (`docs/index.mdx`)** · REWRITE · P0 · contributor · KW: beagleterm developer docs.
- T: `BeagleTerm developer docs - architecture and protocols`
- M: `Understand how BeagleTerm is built: a .NET session server, a Svelte window, WSL and SSH transports, protocols and a plugin API. Read this before contributing.`
- H2: What is here · The session server model (new diagram: window ↔ GUI backend ↔ session server ↔
  WSL/SSH daemons; `beaglectl`, `beagle-web`) · Build and contribute · Protocols and APIs · Plugins ·
  Design records (repo-only link to `docs/design/`).
- Remove "a modern PowerShell terminal", the old diagram, the Claude+Copilot-only AI list. Src:
  `README.md`, AGENTS.md (Architecture).

**`/docs/contributing/`** · NEW · P1. Render the repo's `CONTRIBUTING.md` rather than copying it. The
existing glob has `base: '../docs'`, so adding `'../CONTRIBUTING.md'` to its patterns would give the id
`docs/../contributing`; add instead a second small glob loader to `unionLoader` (base `..`, pattern
`CONTRIBUTING.md`, fixed id `docs/contributing`), and rewrite or exempt its repo-relative links
(`AGENTS.md`, `docs/...`) for `starlight-links-validator`. Fallback: a short stub page that links to
the file on GitHub. T `Contributing to BeagleTerm - build, test and submit` · M `Build BeagleTerm from source with the .NET 10 SDK, pnpm, PowerShell 7 and tman, run the test gate, and open a pull request that passes review. Start right here.`
Src: `CONTRIBUTING.md`, `SECURITY.md`.

**`/docs/architecture/session-server/`** · NEW · P1 · KW: beagleterm architecture. File
`docs/architecture/session-server.md`. T `Session server architecture - the tmux model | BeagleTerm` ·
M `Learn why BeagleTerm's session server owns every terminal, chat and layout, how the window attaches and detaches, and what a server restart keeps on disk.` H2: Processes · Ownership is not lifetime ·
The bridge is the lifetime boundary · Reattach paints the screen · Restart keeps the record · Remote
deployment (→ `features/session-server-deployment`). Links to article 2. Src: AGENTS.md Architecture.

**`/docs/protocols/program-question/`** · KEEP · P2: append `program-question-design-notes.md` as a
"Design notes" section (anchor `#design-notes`). **`/docs/plugins/development/`** · KEEP · P2: merge
`docs/guides/plugin-development.md` into it; verify both against `docs/design/plugin-architecture.md`.
**`/docs/auto-update/`** · KEEP · P2: retitle "Releases and the update feed"; receives the guide's
"Publishing a release" section.

---

## 6 Migration mapping and redirects

**Mechanism.** GitHub Pages has no server redirects; Astro's `redirects` (in `site/redirects.mjs`)
emits a meta-refresh page with `rel=canonical` to the target. Every entry below goes in that file;
every old URL is already listed in `site/scripts/old-urls.txt` and checked by
`site/scripts/check-old-urls.mjs` in CI. No chains: an entry points at the final URL. Redirect pages are
excluded from the sitemap. Anchors (`#...`) are honoured by browsers after a meta refresh.

### 6.1 Redirect table (complete, staged)

Paths are under `/beagle-term`. **Ships with** (new in v2) is the PR that adds the redirect: a redirect
never lands before its target page exists, and the old page stays live until then. Until a merge
ships, the old `docs/` page keeps its URL and the guide links to it.

| Old URL | New URL | Reason | Ships with |
|---|---|---|---|
| `/guide/compare/overview/` | `/compare/` | compare moves top level (LP) | P0, compare move (files already moved) |
| `/guide/compare/terminals/` | `/compare/terminals/` | same; moved as-is | P0, compare move |
| `/guide/compare/multiplexers/` | `/compare/multiplexers/` | same; moved as-is (v2: was → `tmux-zellij/`) | P0, compare move |
| `/guide/compare/shells/` | `/compare/shells/` | same; moved as-is | P0, compare move |
| `/guide/compare/agent-clis/` | `/compare/agent-clis/` | same | P0, compare move |
| `/docs/getting-started/installation/` | `/guide/install/` | duplicate of the guide's install page | P0, `/guide/install/` rewrite |
| `/docs/getting-started/quick-start/` | `/guide/first-session/` | duplicate | P0, Quick start rewrite |
| `/docs/features/ai-integration/` | `/guide/features/coding-agents/` | stale duplicate | P0, coding-agents rewrite |
| `/docs/getting-started/configuration/` | `/guide/reference/configuration/` | user reference | P1, configuration page |
| `/docs/features/background-jobs/` | `/guide/features/background-and-dock/` | user task | P1, dock rewrite (merge) |
| `/docs/features/remote-files/` | `/guide/features/file-transfer/` | user task | P1, file-transfer merge |
| `/docs/features/secrets-backup/` | `/guide/features/secrets/` | user task | P1, secrets page |
| `/docs/guides/plugin-development/` | `/docs/plugins/development/` | two plugin guides merged | P2, plugin merge |
| `/docs/guides/plugin-development-guide/` | `/docs/plugins/development/` | **re-point** the existing entry (today → `/docs/guides/plugin-development/`, which would then chain) | P2, same PR as the row above |
| `/docs/protocols/program-question-design-notes/` | `/docs/protocols/program-question/#design-notes` | merged as appendix | P2, design-notes merge |
| `/guide/llms.txt`, `/guide/llms-full.txt` | same body as `/llms.txt`, `/llms-full.txt` | a `.txt` cannot meta-refresh; served copies (§3) | P0, with the unified site |

**Round-up rows:** a competitor's row leaves `terminals.md` or `multiplexers.md` only in the PR that
ships its own head-to-head page, and is replaced by a one-line link to it. Nothing is ever missing
between the two.

**Removed entry:** `'/blog': '/'` in `site/redirects.mjs` — delete in the PR that ships `/blog/` (P1).

**Not redirected, by design:** `docs/README.md` and `docs/design/**` (never published);
`docs/marketing/**` and `docs/content/**` (excluded before they are ever published, §8 item 1).

Every retired `docs/` file is deleted in the same PR as its redirect, and
`scripts/check-install-links.sh` drops `docs/getting-started/installation.md` from `FILES` in that PR.

### 6.2 User guide pages (all of `site/src/content/docs/guide/`)

| Action | Pages (URL under `/beagle-term/guide/`) | Redirect |
|---|---|---|
| keep URL, rewrite | `/` (`index.mdx`, drops splash), `install/`, `first-session/` (title "Quick start"), `features/persistence/` (transcripts), `features/remoting/`, `features/live-output/` (sorting), `features/background-and-dock/` (MCP section → `agents/plugin/`; absorbs background-jobs), `features/coding-agents/` (plugin section → `agents/plugin/`; absorbs ai-integration), `reference/limitations/` | none |
| keep URL, edit | `features/file-transfer/` (absorbs remote-files), `features/port-forwarding/`, `features/bash/`, `features/agents-in-beagleterm/`, `features/phone-access/`, `reference/auto-update/` (publishing → `docs/auto-update.md`), `reference/environment/` (add variables), `reference/problem-report/` | none |
| move (done: `git mv` in `2ea97c01`) | `compare/overview/` → `/compare/` (`index.md`); `compare/terminals/` → `/compare/terminals/` (rows leave only as their own pages ship); `compare/multiplexers/` → `/compare/multiplexers/` (tmux/Zellij rows → `/compare/tmux-zellij/` at P0; the rest is the remote-tools round-up); `compare/shells/` → `/compare/shells/`; `compare/agent-clis/` → `/compare/agent-clis/` (fixed) | yes (§6.1), P0 |

### 6.3 Developer docs (every `docs/` page; URL `/beagle-term/docs/<path>/`)

| Action | Files | Redirect |
|---|---|---|
| rewrite in place | `index.mdx` | none |
| keep, gains merged content | `auto-update.md` (retitled "Releases and the update feed"; gains the guide's publishing section), `plugins/development.md` (absorbs `guides/plugin-development.md`), `protocols/program-question.md` (absorbs design notes as `#design-notes`) | none |
| keep (unchanged URL; guide pages link to them) | `api/messages.md`, `api/overview.md` (API index), `api/plugin-api.md`, `architecture/capability-plane.md`, `architecture/git-rpc-authority.md`, `current-source-security-verification.md`, `features/browser-watch.md`, `features/checks.md`, `features/e2e-testing-barriers.md`, `features/events.md`, `features/fleet-allocation.md`, `features/fleet-leases.md`, `features/focus.md`, `features/git-integration.md`, `features/http-client.md`, `features/notifications.md`, `features/performance-profiling.md`, `features/process-messaging.md`, `features/program-status.md`, `features/project-config.md` (linked from 14 source files), `features/project-view.md`, `features/provenance.md`, `features/readonly-terminals.md`, `features/session-server-deployment.md`, `features/shutdown-alerts.md`, `features/smart-completions.md`, `features/surfaces.md`, `features/term-watch.md`, `features/terminal-modes.md`, `features/terminal-socket-protocol.md`, `features/widgets.md`, `guides/agent-templates.md` (linked from 5 source files), `guides/ai-cli-hooks.md` (linked from 4 source files), `guides/deliver-to-agent.md`, `plugins/manifest.md`, `protocols/program-edit.md`, `stories/production-user-journeys.md`, `stories/session-user-stories.md` | none |
| retire → merge into guide | `features/ai-integration.md` → `/guide/features/coding-agents/`; `features/background-jobs.md` → `/guide/features/background-and-dock/`; `features/remote-files.md` → `/guide/features/file-transfer/`; `features/secrets-backup.md` → `/guide/features/secrets/`; `getting-started/configuration.md` → `/guide/reference/configuration/`; `getting-started/installation.md` → `/guide/install/`; `getting-started/quick-start.md` → `/guide/first-session/` | yes (§6.1), each in the PR named in its "Ships with" cell |
| retire → merge within docs | `guides/plugin-development.md` → `/docs/plugins/development/`; `protocols/program-question-design-notes.md` → `/docs/protocols/program-question/#design-notes` | yes (§6.1), P2 |
| not published | `README.md`, `design/**` (excluded); `marketing/**`, `content/**` (exclusion added, §8 item 1) | none |

Source-code links checked with `git grep "docs/<path>"` on `bt-public` main (excluding `site/` and
`docs/marketing/`): of the nine retired files only `getting-started/installation.md` is referenced
(`scripts/check-install-links.sh`) and `features/secrets-backup.md` (`docs/design/secrets/SPEC.md`);
both references are updated in the same PR.

---

## 7 Hub (dev.standardbeagle.com) changes

The hub repo (`standardbeagle/standardbeagle.github.io`) has two states: `main`, a static `index.html`
with sections **AI agents & MCP**, **Databases & APIs**, **Shells & libraries**; and the in-flight
branch `feat/astro-hub`, an Astro rebuild that already carries `src/content/tools/beagle-term.json`.
Apply the change to whichever is live when the BeagleTerm site ships; both are specified.

**Section:** AI agents & MCP (unanimous in the council; the hub's audience comes for agent tooling,
and `beaglectl mcp` belongs there). On `feat/astro-hub` the entry's `category` is `terminal`; keep it
if that build renders a terminals section, else set it to the agents category.

### 7.1 Static hub (`main`)

**`index.html`, first card in "AI agents & MCP":**

```html
<a class="card" href="/beagle-term/">
  <h3>BeagleTerm</h3>
  <p>
    The terminal where your shells and coding agents keep running after you close it, on Windows,
    in WSL and over SSH. Agents ask you in one Inbox; beaglectl and an MCP server let them drive it.
  </p>
  <span class="meta"><span>C#</span><span>MCP</span><span>Beta</span></span>
</a>
```

The `Beta` tag reflects the channel on ship day: drop it if the stable release is out by then (v2).

**`sitemap-sites.xml`** (after the `/` entry, matching the existing format):

```xml
  <url><loc>https://dev.standardbeagle.com/beagle-term/</loc><priority>0.8</priority></url>
```

**`sitemap.xml` index.** The unified site emits `sitemap-index.xml` (an index) and `sitemap-0.xml`, and
`astro.config.mjs` copies `sitemap-0.xml` to `sitemap.xml` for the old Docusaurus URL. A sitemap index
may not list another index, so list the child:

```xml
  <sitemap>
    <loc>https://dev.standardbeagle.com/beagle-term/sitemap-0.xml</loc>
    <lastmod>YYYY-MM-DD</lastmod>  <!-- the Last-Modified the host serves on deploy day -->
  </sitemap>
```

Add `beagle-term/sitemap-0.xml` to the `curl -sI` refresh loop in that file's comment. Do not list
`/beagle-term/guide/sitemap-0.xml` (it stops existing when the guide site is replaced).

**`404.html` list** (first item, keeping the list's order by section):

```html
        <li><a href="/beagle-term/">BeagleTerm</a></li>
```

### 7.2 Astro hub (`feat/astro-hub`)

| File | Change |
|---|---|
| `src/content/tools/beagle-term.json` | `docsUrl` unchanged (`/beagle-term/guide/` stays valid), `homeUrl` (`/beagle-term/`) is the card link; `tagline` → "The terminal where your shells and coding agents keep running after you close it"; `metaDescription` → "BeagleTerm keeps shells, builds and coding agents running on a session server after you close the window, on Windows, in WSL and over SSH. Agents ask you in one Inbox."; `primaryKeyword` → "terminal for AI agents" (LP row 1); `install` → link to `https://dev.standardbeagle.com/beagle-term/download/`; `screenshots` → replace the problem-report dialog with the hero still once captured; `cautions` → drop the "/beagle-term/ returned 404" note once the site is live |
| `src/lib/projects.mjs` | replace the two BeagleTerm entries (`/beagle-term/guide/` and `/beagle-term/`) with one: `{ path: '/beagle-term/', sitemaps: ['https://dev.standardbeagle.com/beagle-term/sitemap-0.xml'] }` (`project-sitemaps.mjs` reads `sitemap-index.xml` live and flattens it; this is the offline fallback) |
| `src/pages/404.astro` | if it lists projects from `projects.mjs`, nothing; otherwise add the same `<li>` as 7.1 |
| `src/content/blog/beagleterm-public-launch.md` | link to `/beagle-term/` and `/beagle-term/download/`, not `/guide/` |

Hub title unchanged ("Standard Beagle — developer tools, MCP servers, and agent infrastructure").

---

## 8 Content corrections

Fix before any launch post (LP Top 10, item 1). Items 1-7, 21 and 22 are P0.

| # | Where (file) | Stale or contradictory claim | Fix | Source |
|---|---|---|---|---|
| 1 | `site/src/loaders/repo-docs.ts` | Glob `**/*.{md,mdx}` excludes only `design/**` and `README.md`; after rebasing on main it publishes `docs/marketing/**` (launch plan, unreleased drafts) and later `docs/content/**` | add `'!marketing/**'`, `'!content/**'` | `git ls-tree origin/main docs/marketing`; branch base predates PR #249 |
| 2 | `guide/reference/limitations.md`, `compare/index.md` (was `guide/compare/overview.md`), `guide/index.mdx` ("Where it stands") | Client is Windows 11 x64 only; macOS and Linux build from source | Windows 11 x64 (installer, self-updating); Linux x64 archive (.NET 10 runtime, no self-update); macOS unsigned preview, untested on a Mac, no archive in the current release | `README.md` Status; `guide/install.md` |
| 3 | `limitations.md`, `compare/index.md` | "No DCS handling, so no Sixel" | Sixel and iTerm2 inline images are supported and survive reattach while on screen; keep the OSC 52 and OSC 133 gaps | AGENTS.md "Inline images survive a reattach"; `third_party/XTerm.NET` `EMULATOR-GAPS.md` |
| 4 | `limitations.md` (Interface), `live-output.mdx` | "Object tables do not sort or filter" | Grids sort, filter and group inline; the selection is `$sel`. Label `LiveTable.astro` as sample data or replace with a capture | `object-grid/grid-view.ts`, `ObjectTable.svelte` |
| 5 | `features/persistence.md` | "Transcripts are kept 7 days by default" (contradicts `reference/environment.md`) | Nothing deletes a transcript by age or size; the live file is capped at 8 MB and its older half moves to a `.archive` file | AGENTS.md "What a restart keeps"; `environment.md` |
| 6 | `compare/agent-clis.md` | "No MCP server" | `beaglectl mcp` is an MCP server; the agent plugin adds 15 skills | `tools/beaglectl/agent-plugin/beagleterm/.mcp.json`, `skills/` |
| 7 | `site/src/data/landing.mjs` | Card "Built-in coding agents"; title "a desktop terminal whose sessions outlive the window" | "Coding agents you bring" (no model of its own); title and pitch from §5.1 | `compare/agent-clis.md` "What it does not add"; LP pitch |
| 8 | `docs/index.mdx` | "a modern PowerShell terminal"; diagram without the session server; AI = Claude + Copilot | §5.5 rewrite | `README.md`; AGENTS.md Architecture |
| 9 | `features/background-and-dock.md` | MCP server "offers" ten tools | It exposes many more tool groups (messages, notices, interviews, surfaces, desktops, fleet, backlog, events); link `/guide/reference/mcp-tools/` | fact pack MCP list |
| 10 | `features/background-and-dock.md` | "Dock cards never show `stalled`" | Verify: `DockCard.svelte` (line ~136) says "A chat's ring can turn stalled with time", while terminal cards never report it. State it per card type | `src/BeagleTerm.Frontend/src/lib/components/DockCard.svelte` |
| 11 | `features/background-and-dock.md` | App dir given only as `%USERPROFILE%\.local\opt\beagle-term` (`tman install-win`) | Also `%LOCALAPPDATA%\BeagleTerm` (Setup.exe); move both to `reference/paths/` | `install.md` |
| 12 | `features/coding-agents.md` | "on macOS hosts it falls back to self-reports" while remote hosts are Linux x64 only | "on a macOS client's local sessions" | `README.md` Status |
| 13 | `compare/multiplexers.md` | "or you work from a non-Windows machine, tmux … works today" | Linux client ships; keep the macOS-client and non-x64-host caveats | `README.md` |
| 14 | `install.md` | winget command shown as if available | Mark "not listed yet": manifests are built only for stable tags | `.github/workflows/release.yml` (winget manifests step) |
| 15 | `install.md`, `phone-access.md` | `beagle-web` "ships beside BeagleTerm.exe" (Windows only implied) | It ships in the Linux package too unless built with `BEAGLE_NO_WEB=1` | `scripts/build.sh` lines 7, 207-222 |
| 16 | `README.md` | "A Windows desktop terminal"; "Documentation sites: two sites"; guide links to `/beagle-term/guide/install/` | Pitch line; one site; links to `/beagle-term/download/` and `/beagle-term/guide/install/` | this plan |
| 17 | all `compare/*.md` | Versions inline, dated 2026-11-06 | One `ResearchNote` per page; re-verify before launch, Warp monthly | LP Comparison pages |
| 18 | `docs/marketing/launch-plan.md` | Two pitch lines (Positioning: 14-word agent line; Decisions §3: persistence line) | Product owner picks (§10.1); the site uses the Decisions line meanwhile | LP |
| 19 | `docs/marketing/drafts/article-agent-inbox-phone.md` frontmatter | venue "blog (canonical)" vs LP keyword map `/use/claude-code-on-phone/` | canonical = `/use/claude-code-on-phone/` | §5.2 |
| 20 | hub `feat/astro-hub` `beagle-term.json` | `cautions`: "/beagle-term/ returned 404"; `docsUrl` = guide | update at ship (§7.2) | — |
| 21 | P0 drafts in the worktree (`2ea97c01`, unreviewed): `download.md`, `privacy.md`, `compare/tmux-zellij.md` | `download.md` title tag "…Windows, Linux and macOS preview" and a version in body sentences not wired to `release.mjs`; `privacy.md` meta "See exactly what BeagleTerm sends…" (the blocked claim); `tmux-zellij.md` cites Zellij 0.44 and 0.45 | §5.1 titles and metas; wire versions per §3; one Zellij version, dated | this plan; fact pack §Telemetry |
| 22 | drafts `compare/index.md`, `compare/tmux-zellij.md`, `guide/troubleshooting.md` | "On Linux, live server upgrade hands terminals to the new server without stopping them"; "live-upgradeable servers hand terminals over" | **Resolved (v2.1).** `docs/design/live-upgrade.md` status: phase 1 (the Linux handover, used by the redeploy of WSL/SSH hosts) is built, Windows follows; commit `56a6d6ca` is contained in tag `v1.2.0-beta.1`. The drafts' "Linux only" wording matches. Still owed: a user-facing note in the guide and the release notes | `docs/design/live-upgrade.md`, `src/BeagleTerm/Pty/Transport/AutoLiveUpgrade.cs` |

Not a correction (checked): the council flagged `beaglectl web status/stop` in `phone-access.md` as
undocumented in the usage list; both exist (`tools/beaglectl/web.go`, `case "status"`, `case "stop"`).

---

## 9 Drafting order for the writer

Ordered by launch gate, then by search value. Dates follow the launch plan (stable the week of Dec 15;
Show HN Tue 2027-01-12).

| Step | Pages / work | Why now |
|---|---|---|
| 1 | §8 items 1-7, 21, 22 (loader exclusion; limitations, compare overview, guide index, persistence, live-output, agent-clis, landing card; draft fixes; live-upgrade claims) | LP hard gate; a Show HN reader who finds a contradiction stops trusting the rest |
| 2 | P0 redirects only (§6.1 "Ships with" = P0: five compare moves, installation, quick-start, ai-integration, `llms.txt` copies); `release.mjs` + `check-install-links.sh` `FILES` (incl. `download.md`, `install.md`); `lastUpdated` on | structural; everything after links to these URLs. The compare files are already moved; this step adds their redirects |
| 3 | `/` (landing.mjs) and `/download/` (`download.md`), both channel variants | conversion pages; hero video slot ready for the survival take; stable is due the week of Dec 15 |
| 4 | `/use/` index, `/use/keep-claude-code-running/` (publish article 1 as drafted) | the top nav links `/use/`; LP: article 1 must be indexed before Show HN |
| 5 | `/guide/first-session/`, `/guide/install/`, `/guide/first-agent/`, `/guide/troubleshooting/` | the evaluator's path after download, and where install errors land |
| 6 | `/guide/inbox/`, `/guide/features/coding-agents/`, `/guide/agents/plugin/` | second differentiator; MCP is the hub audience's hook |
| 7 | `/guide/reference/beaglectl/`, `/guide/reference/mcp-tools/` (hand-written), `/guide/reference/limitations/` | reference that every other page links to |
| 8 | `/compare/`, `/compare/tmux-zellij/`, `/compare/warp/`, `/compare/agent-clis/` (and the rows they take out of the round-ups); `/use/tmux-for-windows/` | LP: comparison pages over the holiday weeks; article 4 before Show HN |
| 9 | `/privacy/` (variant (b) now; (a) with the release that carries the opt-out, §10.2), `/changelog/` (tag + link, interim M) | trust pages linked from Show HN comments |
| 10 | `/docs/` rewrite; docs title/meta clamping in `repo-docs-meta.mjs` | stale positioning on the contributor front door; over-long generated titles |
| 11 | P1 batch A, launch week: `/use/claude-code-on-phone/` (article 3), `/use/parallel-coding-agents/`, `/compare/claude-code-remote-control/` (only with dated research) | LP: article 3 in launch week for r/ClaudeAI |
| 12 | P1 batch B, week 2: `/use/claude-code-over-ssh/`, `/use/claude-code-wsl/`, `/use/powershell-objects/`, guide remoting/ports/file-transfer/dock (with their redirects), agents hooks/teams, `/compare/windows-terminal/`, `/compare/conductor-claude-squad/`, round-up refresh | LP articles 5-7 in week 2 |
| 13 | `/blog/` index + article 2 (remove `'/blog'` redirect; add Blog to the nav), `/docs/architecture/session-server/`, `/docs/contributing/` | LP: 1-2 weeks after Show HN, as a regular HN story |
| 14 | P1 reference and help: slash commands, configuration, secrets (with their redirects), environment, paths, auto-update, FAQ; beaglectl drift check and MCP generation | fills NEEDS SOURCE items as they are verified |
| 15 | P2: `/use/claude-code-without-tmux/`, herdr, Wave, WezTerm, shells refresh, `/videos/`, docs merges (with their redirects) | LP week 3-4 and later |

Every step that ships a target page also adds the back-links the §2 link rule held back ("from P1" entries).

---

## 10 Open decisions for the product owner

| # | Decision | Options | Recommendation |
|---|---|---|---|
| 1 | Pitch line | (a) "The terminal where your shells and coding agents keep running after you close it" (LP Decisions); (b) "The terminal where coding agents keep running, and ask you when they need you" (LP Positioning); (c) agent-first "A persistent terminal for coding agents that tells you when they need you" | **(a)**. It leads with the claim a reader can check in 20 s and names shells, which keeps audience 4 in. The Inbox carries the second beat in the hero subline. |
| 2 | PowerShell SDK telemetry before `/privacy/` ships | (a) set `POWERSHELL_TELEMETRY_OPTOUT=1` for the hosted SDK, verify, then state "only the update check"; (b) publish the question as open; (c) verify what the SDK sends and document it | **(a)**, but it is a code change that reaches users only in a release after v1.2.0-beta.1. So publish `/privacy/` with (b) at step 9 and switch to (a)'s wording, stated per version, when the release that sets the opt-out ships. |
| 3 | Developer docs navigation | (a) separate sidebar topic (`starlight-sidebar-topics`); (b) today's two top-level groups | **(a)** if a release supports Starlight 0.42.10; otherwise (b) until one does. |
| 4 | Changelog source | (a) generated from `beagle-term-releases` release bodies at build; (b) hand-written `CHANGELOG.md`; (c) link out only | **(a)**: one source, no drift. It means v1.2.0-beta.1 needs user-facing release notes written now. |
| 5 | Comparison pages at launch | (a) LP's first three (tmux/Zellij, Warp, Claude Code Remote Control) before Show HN; (b) tmux/Zellij and Warp only, Remote Control after fresh research; (c) round-ups only | **(b)**. The Remote Control facts in hand are one LP table row; a thin head-to-head is worse than none, and the "Choose X instead if…" rule cannot be met yet. |
| 6 | Site analytics (new in v2) | (a) none: the conversion goal stays qualitative and the proxy is GitHub release download counts; (b) a privacy-preserving, cookie-less page counter, disclosed on `/privacy/` | **(a)** for launch. "No analytics" is easier to state on a page that already carries one open question; revisit (b) only if the download counts cannot answer what the launch needs. Either way `/privacy/` says which. |

---

## Appendix: where the council agreed and split

The critique round had two complete reviews of v1, opus and fable. Both scored it 7/10, "ship with
changes". astra and glm returned nothing by the time v2 was written (empty files); a late review gets
folded into v3. The v1 synthesis of the four first-round proposals (URL roots, `/docs/` kept, one
remoting page, quick-start slug and so on) is unchanged, and both critics listed those choices under
"Keep".

**Agreed (both critics; all adopted):**

- The `/use/` index must be P0, because the top nav links it on launch day.
- `/use/claude-code-on-phone/` needs one priority. It is now P1, launch week.
- Redirects need staging. §6.1 now has a "Ships with" column. All five compare moves are P0 and
  as-is, and a round-up row leaves only when its head-to-head ships.
- Keyword collisions in rows 1/5/24/25. "terminal for claude code" goes to `/`, agent-clis is retitled
  as a comparison, and first-agent takes a branded setup query.
- Title length: the agents page title was 62 characters. Developer-docs titles and metas are now
  clamped, and every title over 60 characters is logged.
- `/privacy/` meta must not claim to be exhaustive. It now has two variants, the SDK point is stated
  per version, and it is gated on the release that sets the opt-out.
- `/download/` and `/guide/install/` titles drop macOS and the version. Release data comes from
  `release.mjs`.
- The conversion metric cannot be measured. It is now a qualitative goal, with download counts as the
  proxy and decision 6 added to §10.
- Both kept: `/guide/` and `/docs/` as roots, the loader exclusion as P0 item 1, a single
  `release.mjs`, the comparison rules with 10.5(b), and the NEEDS SOURCE discipline.

**Split, and how v2 resolved it:**

| Topic | opus | fable | v2 |
|---|---|---|---|
| Multiplexers remainder | keep remote-tools rows in `tmux-zellij` until `remote-tools` ships | move `remote-tools` as the remainder at P0 | neither: `multiplexers.md` already sits at `/compare/multiplexers/`, so it keeps that URL as the remote-tools round-up; no `remote-tools/` URL |
| agent-clis title | "…a host, not an agent" | "BeagleTerm vs Claude Code, Codex CLI and Gemini CLI" | the "vs" title (`BeagleTerm vs Claude Code, Codex CLI and Gemini CLI`), with "a host, not an agent" as the page's first line |
| first-agent keyword | "start claude code in beagleterm" | "beagleterm claude code setup" | "beagleterm claude code setup" |
| Privacy fix | state the SDK per version; gate on the release | a second meta for fallback (b) | both |
| beaglectl reference | hand-write at P0, generate at P1 (should-fix) | generate from dispatch or fix the usage text, fail the build on drift (must-fix) | hand-write at P0 from usage + `commandNames`; drift check at P1 |
| Beta wording | the version in the `/download/` meta only | channel and version everywhere, winget, the hub tag | fable's scope: beta and stable variants, nothing channel-specific in T/M |
| `/blog/` at P0 | keep the index, out of the nav | not raised | moved to P1 with article 2; the redirect stays until then |

**Critique round: what changed.**

- *Adopted, raised by both critics:* all eight items listed under "Agreed".
- *Adopted, raised by one critic and checked against the repo:*
  - Beta/stable variants (fable 1): the fact pack says no stable release exists, and stable is due
    before Show HN.
  - Link rule and its violations (fable 2): checked brief by brief; now a §2 rule.
  - Duplicate pairs: `powershell-objects`/`live-output` and `without-tmux`/`teams` (fable 5). Checked
    against v1's own H2 lists; they now split by depth.
  - beaglectl source (fable 6), partly. In the worktree the usage text already lists
    `web start|stop|status` and `secret list|has|run`, but `msg` is dispatched with no usage line.
  - `llms.txt` (fable 8): `origin/main` serves `site/guide/src/pages/llms{,-full}.txt.ts`, and the paths
    are missing from `old-urls.txt`.
  - herdr (opus 6): live-upgrade code exists (`AutoLiveUpgrade.cs`, PR #158), but no user doc or
    release note does. The BeagleTerm side is now NEEDS SOURCE, and §8 item 22 flags the drafts that
    already make the claim.
- *Should-fix items also taken:*
  - landing "no setup for BeagleTerm"
  - tmux-zellij title leads with the head-to-head
  - CONTRIBUTING via a second loader
  - P0 references hand-written
  - no doubled brand in titles
  - the phone meta says "not the public internet"
  - rows 14/41/42 separated
  - Zellij version, the step-1 item range, and the interim changelog meta
- *Rejected:* nothing outright. One must-fix was partly rejected: fable 3's new `remote-tools/` URL,
  because the moved file already provides that page at `/compare/multiplexers/`. Also not taken:
  removing the hard-coded tag from `download.md` body text. It is enough to wire it to `--bump` (§3),
  because the critics' rule covers titles and metas.
- *Implementation facts reflected:*
  - The compare files have been moved (`2ea97c01`).
  - `/download/` and `/privacy/` are Starlight `.md` pages. The new P0 drafts (troubleshooting, FAQ,
    `use/index`, `tmux-for-windows`, `tmux-zellij`, `warp`, the guide pages) are marked "drafted" in
    the map.

**Critique round 2 (astra on v2, 8/10, "ship with changes").** astra and glm timed out on round 1's
input; astra reviewed v2 (sections 1-4, 6, 8-10). Its must-fix items and their status on branch
`docs/site-content`:

| # | Item | Status |
|---|---|---|
| 1 | `--bump` substitutes a tag string only; it cannot drop the `beta-` asset prefix or rewrite channel prose, and the checker rejects `releases/latest/download/` | Open. Make `release.mjs` authoritative, move release-dependent pages to `.mdx`, and teach the checker both URL conventions before the first stable release. |
| 2 | Install, quick-start and AI-integration redirects scheduled before their replacement pages | Adopted: those redirects ship with steps 5 and 6, never in step 2. |
| 3 | Moved `compare/shells.md` linked `../../features/...`, which leaves `/guide/` from its new URL | Fixed in this branch (links now `../../guide/features/...`); all moved pages' outbound links checked. |
| 4 | `guide/features/remoting/` said `/wsl` gets port forwarding | Fixed in this branch: forwarding is `/workspace` only. |
| 5 | Round-up compare pages kept stale platform claims while "every comparison is verified before launch" | Partly fixed: the Linux-client and macOS claims in `multiplexers.md` and `terminals.md` are corrected; a dated re-verification of competitor rows stays P0 before any launch post. |
| 6 | `/privacy/`'s final wording "only the update check" overstates what an SDK opt-out proves | Adopted: the final wording is scoped to automatic telemetry and update checks, separate from connections the user starts. |
| 7 | `check-old-urls.mjs` does not reject redirect chains or check fragments | Open: add both `plugin-development` paths to the snapshot, reject chains, verify `#design-notes`. |
| 8 | Corrections 14-16 and 20 had no P0 owner | Adopted: winget and Linux `beagle-web` belong to the install rewrite (done in this branch); README migration and the hub's 404 note ship with the unified-site deploy. |

Should-fix items adopted: `ResearchNote` carries an explicit `verifiedOn` date separate from Starlight's
`lastUpdated`; the beaglectl drift check (names against dispatch, including `msg`) is P0, generation P1;
phone access and Agents in BeagleTerm join step 11; `/use/claude-code-without-tmux/` owns the decision
and `/guide/agents/teams/` owns configuration.

**Added in v2.1 at the product owner's request: herdr and Rex.** Both are P0 head-to-heads, researched on
2026-12-12 from primary sources only (vendor sites, docs, GitHub changelogs, the founder's blog):

| Product | Versions as of 2026-12-12 | Primary sources |
|---|---|---|
| herdr | Herdr app 0.1.21 (2026-12-08), herdr-core / `hc` 0.1.23 (2026-12-01), Herdr TUI v0.9.5 (2026-10-14) | herdr.dev, herdr.dev/core/, herdr.dev/mobile/, github.com/herdrdev/{herdr,herdr-core,herdr-app} changelogs and releases |
| Rex (Superlogical, Mitchell Hashimoto's company; "the hashi terminal") | Mac 1.0.1-preview.2 (2026-12-08), iOS 1.0.2 (2026-12-11), Windows 0.1.1-preview.55 alpha (2026-12-11), Server 1.0.2-preview.3 (2026-12-10) | superlogical.com/rex, /rex/docs, /rex/changelog; mitchellh.com/writing/superlogical (2026-07-29) |

The live-upgrade credit is now dated on both sides: herdr shipped an opt-in handoff in TUI v0.6.3 (2026-05-27)
and made it the default in `hc update` from herdr-core 0.1.10 (2026-10-23); BeagleTerm's Linux handover was
committed 2026-12-07 and released in v1.2.0-beta.1 (2026-12-11). The `/compare/herdr/` brief in §5.4 is
superseded by the drafted page; its keyword is "herdr vs BeagleTerm", and Rex's is "rex terminal vs BeagleTerm".
Unverified and left out of both pages: Rex's license and pricing (a EULA is "In progress"), a non-preview Rex for
Mac 1.0, whether `hc update` keeps terminals running on Windows and package-manager installs.
