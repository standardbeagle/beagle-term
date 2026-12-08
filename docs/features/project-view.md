# Project view

What every project is doing, across every host the window is connected to: a mini view in the dock
sidebar (one line per project) and a detail panel opened from it, the way the Fleet lines open the
Fleet panel.

## Where the data comes from

Each host's session server answers `project.summary` (capability `projectsummary`,
`SessionServer/Capabilities/ProjectView/`). It aggregates what that daemon already holds, per project
(the repository's `ProjectRegistry` key: `origin:` for a repository with a remote, `repo:` without one,
`folder:` for a registered folder):

| Section | Shows | Source on the host |
| --- | --- | --- |
| Timing | time the project has had terminals; agents' time working / waiting on the user / idle; when an agent last waited, or since when one waits | `ActivityLedger`, fed by `ActivityPublisher`'s 1s classification tick (in memory; a gap over 30s is not charged) |
| Agents | terminals and agents by state, each with its branch, state duration and time split; a button to show the terminal | live `ManagedProcess`es, `ActivityClassifier`, `RepoIdentityCache` |
| Resources | CPU (% of one core), resident memory and process count of each terminal's process tree, listening ports, totals | `/proc` (`ProcessTreeProbe`; Linux and WSL — other hosts show a dash) |
| Tests & Builds | per check (kind + tool): last 12 outcomes, pass count, median duration, direction; flaky suspects (a test that failed and whose check later passed); recent runs | `CheckStore` (bounded: 100 finished runs, persisted in `checks.json`) |
| Features | each working tree (branch or linked worktree) with terminals in it, agent count, last commit | `RepoIdentityCache`; `git log -1` in detail mode only (cached 60s, 3s budget) |
| Prompts | each prompt an agent was given, how its turn ended, the files it wrote, the checks and operations that started while it ran; a jump to the terminal | `TurnLedger`, fed by `turn.report` |

Counts also include unread notices (`PostStore`) and operations started with `beaglectl op start` /
`run_command` (`OperationStore`, only those launched as operations).

A project is listed while it has a terminal, a running check or operation, or one that finished in the
last 6 hours. A listing carries no turns and reads no commits; `project.summary {key}` (detail) does.

## Prompts: `turn.report`

**Installed on every host, with no setup.** The hooks ship inside the agent plugin that every package and every
WSL/SSH payload carries beside `beaglectl` (`agent-plugin/beagleterm/hooks/hooks.json`). The daemon names that
plugin in each terminal's `CLAUDE_CODE_PLUGIN_DIRS` (`AgentPluginEnvironment`, applied by `PtyEnvironment.Build` to
every PTY and pipes process), so every Claude Code 2.1.280+ started in a BeagleTerm terminal on that host loads
them for that session only. Nothing is written to the user's config. `agent_plugin_hooks_test.go` holds the file
to the CLI: each command is a real `beaglectl <verb> hook <event>`, under the event it was written for, and the
activity and turn hooks are all there. `verify-package` refuses a package or payload whose plugin has no turn
hooks. An older Claude Code ignores the variable; `beaglectl plugin install` covers that case.

The agent plugin's hooks (`hooks.json`) run `beaglectl turn hook user-prompt-submit | post-tool-use |
stop`, which send `turn.report {event: "prompt", prompt}` / `{event: "tool", files}` / `{event:
"stop"}` with the terminal's process token. The daemon refuses a report without a token that names a
live terminal (`no-identity`), files the turn under the project the terminal stands in at the prompt,
and links it to the checks and operations of that project that started between the prompt and the
stop. Turns are in memory only and bounded: 50 per terminal, 600 in all, 2000 characters of prompt,
50 file paths per turn (the total is still counted), 7 days.

Prompt text is returned only to a connection that declared itself the user's window
(`project.summary {window: true}`); everyone else sees `prompt: null` and `promptsShown: false`.

## The window

The backend's `project:summary` asks the local daemon and every connected host (never starting a
connect) and replies `{hosts: [{hostKey, label, kind, summary, error, unsupported}]}`; with `{hostKey,
key}` it asks one host for one project in detail. The page merges hosts by the window's project key
(`windowKeyOf`: an `origin:` key merges across hosts, `repo:` / `folder:` stay per host) in
`lib/utils/project-summary.ts`. States use the shared activity vocabulary (`activity-state.ts`,
`StateRing`).

Components (`lib/components/project/`): `ProjectDockLines`, `ProjectRunSparkline`, `ProjectPanel`,
and one component per section (`ProjectTimingSection`, `ProjectAgentsSection`,
`ProjectResourcesSection`, `ProjectChecksSection`, `ProjectFeaturesSection`,
`ProjectPromptsSection`), each taking a merged `ProjectView` so another client can reuse them.

## Mobile

A project sheet's **Summary** tab (`src/mobile/components/ProjectSummary.svelte`) shows the six
sections as one column of cards. A phone's project is one host's project, so it asks that host for
that project in detail, `project:summary {hostKey, key}` (in the device gate's Observe scope), and
reads the answer with `parseSummaryHosts` + `mergeProjects` (`src/mobile/project-summary-model.ts`).
It asks only while the tab shows and the page is visible, every 5s. Whole rows are the tap targets: an
agent opens its terminal, a prompt expands to what its turn did and opens its terminal. Bars are SVG,
since the phone's CSP allows no style attributes.

**Prompt text reaches the phone.** The phone is served by the web host, which every daemon knows as
the user's *remote window* (`window: true, remote: true`), so prompts come back with their text. That
is consistent with the device model (AGENTS.md, security item 6; `DeviceGate`): the web host enforces
the device's scopes, and Observe already includes watching any terminal's screen (`screen:watch`),
where the same prompt was typed. A host that withholds it (`promptsShown: false`) gets its turns
listed without text, with a line saying so.
