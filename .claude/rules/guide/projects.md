---
paths:
  - "src/BeagleTerm.SessionServer/Projects/**"
  - "src/BeagleTerm.Frontend/src/lib/components/project/**"
  - "src/BeagleTerm.Frontend/src/lib/utils/rail-projects.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/project-runs.ts"
  - "src/BeagleTerm.Frontend/src/lib/utils/check-run-lines.ts"
  - "src/BeagleTerm.Frontend/src/lib/stores/run-line-sources.svelte.ts"
---

# Projects

**Projects are the daemon's; a path nobody described is asked about.** Each host's daemon keeps a
registry of the projects seen on it (`ProjectRegistry`, `projects.db` beside `desktops.db`,
`project.*`; SPEC §6.4): git repositories from every identity it reads, non-git folders where
something was opened (never home or a root). The window merges hosts by key — an origin merges, a
folder (`folder:<host>|<path>`) is single-system — and shows Recent from it; pins are a flag on an
entry. The Projects lens used to leave every restored tile, agent and task under "Unknown repository"
unless some shell on that host had stood in the repository, because a tile's `startRepo` lives only in
the page that spawned it and nothing ever asked; `projects.svelte.ts` now sends unresolved launch paths
to the host's `project.identify`. Tests use a temp path or `new ProjectRegistry(null)`, never the
real `projects.db`.

**A repository is known by where it really is.** A shell says the folder as it was typed, `/proc` and git with every link followed,
so `RepoIdentityResolver` follows links (`RepoPaths.RealPath`) before it names a root: otherwise one repository has two keys, and its
notices are counted under the other one. An entry recorded under a link's name before that is superseded, like one whose origin
changed: its pin and what is filed move to the new key (`ProjectOffer.Superseded`, `FolderPlaces.RealOf`). A folder in no repository
keeps the name it was opened by. Compare a folder a terminal reports with a checkout only after following links.

**A terminal in no project is not a project** (SPEC §6.6). The daemon still records non-git folders
(pins and notices need a key), but the lens lists a folder as a project only when it is PINNED; every
other terminal the daemon says is in no repository goes to ONE "Other terminals" section at the bottom,
folded by default (`rail.otherTerminalsOpen`), and an unpinned folder is not a Recent project. That rule,
and which builds/tests/CI runs belong to which project, live in `buildProjects` (`utils/rail-projects.ts`,
fed by `projects.svelte.ts`) — never in the component. Runs are info lines, bounded by `selectRunLines`
(`utils/project-runs.ts`), and come from a registry of sources (`stores/run-line-sources.svelte.ts`):
each line carries its own `open()`, label and hint, so the store and the lens name no source. Core
registers the check runs (`utils/check-run-lines.ts`, placed by their path's project key); a feature
outside core registers its own from its own code (fleet's is `components/fleet/fleet-run-lines.ts`,
placed by the one project of its repository's name) — never a `source === '…'` branch in core.
