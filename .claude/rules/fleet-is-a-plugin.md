---
paths:
  - "src/**/*Fleet*"
  - "src/**/*fleet*"
  - "src/**/Fleet/**"
  - "src/**/fleet/**"
  - "tests/**/*Fleet*"
  - "tools/bctl/*fleet*"
  - "tools/lint/core-fleet-allowlist.txt"
---

# Fleet is a plugin, not core

BeagleTerm is a general-purpose terminal. Fleet (leases, tman allocation, agent slots, the Fleet
panel, `bctl fleet`) is moving out of core into a separately built plugin.
`docs/design/plugin-architecture.md` has the design, the accepted decisions and the phases.

## Rule

- **Core must not grow fleet.** Do not add fleet code, fleet names or fleet seams to `src/`, the
  frontend or `tools/bctl`.
- **Fleet changes go to the fleet code itself** (`SessionServer/Fleet/`, `components/fleet/`,
  `fleet*.go`) until their phase moves them.
- **If core needs a hook for fleet, build the generic extension point from the design.** Examples:
  the admission hook, home routing, plugin-sender messages, UI contribution points. Do not build a
  fleet-named one.
- **A core file may not learn about fleet.** Hooks like `DaemonQuestionAnswer` that check a fleet
  prefix by name are the thing to avoid.

## Enforcement

`CoreFleetBoundaryInvariantTests` (fast gate) scans with comments stripped. It flags:

- identifiers that contain `fleet`;
- string tokens that name a protocol or path (`fleet.lease`, `fleet:status`, `BEAGLE_FLEET`,
  `fleet-resources.json`);
- `bctl fleet`;
- outside test files, the bare word `fleet` in a string.

A desktop named "fleet" in a test, or prose in a comment, does not count.

The allowlist is `tools/lint/core-fleet-allowlist.txt`. Each entry is
`<relpath>::<normalized line>  # <phase>`. Fleet's own code is keyed whole: `<dir>::**` for a
directory whose name says fleet (`SessionServer/Fleet`, `components/fleet`), which covers a new file
in it too, and `<relpath>::*` for a fleet-named file elsewhere. It is **shrink-only**: an entry that
no longer matches fails.

- When a fleet feature needs core to call it, build the generic seam and register with it from fleet
  code: a registry keyed by a prefix or an id, an attribute core collects, a frontend map the
  component fills. Core never names the component.

- When a phase moves something out, delete its lines.
- When a fleet PR has to touch core, paste the keys the test prints and say why in the PR.
- Regenerate the keys once after a rebase, not on every merge.
