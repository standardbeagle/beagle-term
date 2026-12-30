---
paths:
  - ".github/workflows/**"
  - "scripts/ci/**"
---

# CI and merging

**Pull requests merge in batches, and the slow jobs run on the batch only.** `test`, `test (linux integration)` and the smoke do
not run on a pull request of this repository. Label it **`merge-ready`** once its own checks (frontend, lints, models, installers)
are green and it is reviewed: the fleet's merge-batch service merges up to five labelled pull requests onto main's tip as one
commit, pushes it as `merge-batch/<id>`, and `merge-batch.yml` runs every check on it once. Green: main moves to exactly that
commit and the pull requests show as merged. Red: the batch is split until the one that breaks it is alone; it gets a comment and
loses the label. **Never merge by hand**: `main` moving under a batch makes it start again. A labelled pull request that cannot
join gets a comment or a notice with the reason. The command that runs the slow jobs on a branch before that is in `AGENTS.md`, § CI. Forks' pull requests run everything themselves on GitHub-hosted machines and are
merged by a maintainer. `scripts/ci/windows-checks-needed.sh` holds the rule. On a pull request no check is then named `test`, so the
required `test` stays pending: that is how a merge past the batch shows. A new check goes in a workflow `merge-batch.yml` calls, and
its job name in the service's list of jobs a batch must have run.
**The queue blames a pull request for a browser spec only when main ran that spec at the same commit and passed it.** So
`browser (linux)` logs `ran-json: {"specs":["tests/x.spec.ts"]}`, the specs that ran to their end (`batch-browser-report.ps1`), also
after a failure. To ask main, the queue pushes an empty commit on main's tip to `merge-batch/<id>` whose message has a line
`only-specs: tests/a.spec.ts tests/b.spec.ts`: `browser` runs exactly these, every other job is skipped, and only then does
`batch-gate` accept a skipped job. A merge commit's line never counts: a pull request's title is in it.
A new job in `merge-batch.yml` needs `only-specs` and its `if`, as the others have.
**The rules run first.** `hygiene` (hygiene.yml, hosted, about 3 minutes) runs every test under `Hygiene/` and the tree scans on each
ready pull request merged with main, and in each merge batch, where a failure stops the whole run. Before you label a pull request, check
that this is green on its latest commit; if main has moved a lot since, update the branch first.
**Run them before a push: `tman affected -Since origin/main`.** `scripts/ci/checks.txt` is the one table from a path to its checks: that
command, `hygiene.yml`, `fast-checks.yml` and `event-subscription-lint.yml` read it (`checks-for.ps1`). A new job of a pull request
needs a `check` line there, with a `run` line when it takes seconds and no build, else a `left` line (`CheckTableTests`).
**A draft runs the GitHub-hosted lints only.** `hygiene` stays off it: 2 to 4 minutes, median 187 s in 25 runs (2026-12-30).
`frontend`, `models` and the tree scans start when it is marked ready
(`ready_for_review`), so keep a stack in draft until it is meant to merge. A job a draft skips has an expression for a name: a
skipped required check counts as passed under a fixed one (`WorkflowDraftInvariantTests`).
**A pull request that touches only frontend or E2E files no test reads skips the Windows .NET job.**
`scripts/ci/dotnet-checks-needed.sh` (base branch) matches paths by prefix: under `src/BeagleTerm.Frontend/` or
`tests/playwright/`, a file is an input of `test` only if `scripts/ci/dotnet-suite-reads.txt` has a `read` line for
it; otherwise only the tests that scan those trees as text (`scan` lines) run, on Linux, as the job `test-scanners`
under the name `test`. `DotnetSuiteReadsTests` fails when a test file names either tree and the list does not
account for it: a test that starts reading a frontend or spec file needs a `read` line, or a change to that file
merges without the test run. (The old rule's `src/*` crossed `/`, so every frontend or spec change ran the whole
Windows suite: 9 of 60 merged PRs, 2026-12-20.)
**`test` is one build and four shards.** `test build` builds the Windows suite once and lists its tests; `test shard 1..4` run
at the same time on whichever Windows runners are free, each with the filter `scripts/ci/test-shards.ps1` makes from
`scripts/ci/test-shards.txt`; a shard runs its share of the gate and of the rest in two processes, as `tman gate` and the rest of the suite do; `test` is green only when every shard passed and together they ran exactly the listed tests, each
once. A new test class needs no line there (shard 1 takes what no line names). When a shard runs long, download the runs'
`dotnet-test-results-*` and write the map anew: `pwsh scripts/ci/test-shards.ps1 -Plan a.trx,b.trx,...`.
`test (linux integration)` runs when `test` does: the tests outside the gate, on Linux, where the Linux-only ones
(live upgrade, job control, the PTY host) are not skipped. `batch-gate` reads it.

**A Windows job's `timeout-minutes` must cover the queue as well as the work.** On a self-hosted runner the
wait for room on the machine (up to 95m) is the job's first step, "Set up runner". A job that ended `cancelled`
there, with no later step and no log, waited out its limit: no test hung. Bound the work with step limits.
