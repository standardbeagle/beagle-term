# Contributing

## Set up

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, and the `tman` task runner. Docker (inside WSL) is needed only for the SSH and PTY end-to-end fixtures.

Run builds and tests through `tman`, not raw `dotnet test` or `pnpm dev`. Every `tman` call cleans up orphaned daemons and dev servers, which otherwise cause DLL lock failures and port 5280 collisions.

```powershell
tman gate        # build plus the unit test gate (about a minute of tests)
tman check       # type check: the app and the browser tests
tman vitest      # frontend unit tests
tman affected    # unit tests that mention what you changed, and the rules over the whole tree
tman e2e1 tests/pty.spec.ts   # one Playwright spec (dev servers must be up)
```

## Before you open a pull request

1. `tman affected -Since origin/main` passes: the tests of what you changed, and the rules CI holds the whole tree to (`hygiene` and the lints). Its last lines name the checks it did not run. For a wide change, `tman gate` too.
2. A change to connection, WSL, SSH, or bridge behaviour has an end-to-end test; unit tests alone are not enough there.
3. New SSH, WSL, or remoting tests never skip silently. Use `[SkippableFact]` with `Skip.If(...)` and a reason.
4. Tests never construct `SessionStore()` without a store; use `TempStore.Create()`.
5. Event subscriptions on long-lived publishers go through `EventSubscriptionTracker`.
6. No private infrastructure names: machine names, tailnet addresses, personal mailboxes, client project names. Use neutral examples (`example-host`, `100.64.0.10`, `/home/dev/work/app`). `bash tools/lint/check-private-names.sh` (or the `.ps1`) checks the tree against `tools/lint/private-names.txt`, which CI runs on every change. That list is stored hashed; add a name with `--hash 'name'` (`-Hash` in PowerShell).

`AGENTS.md` describes the architecture and the invariants behind these rules, and `.claude/rules/` holds one short note per invariant. Read the one that matches the area you are changing.

## Commits

Use conventional commit prefixes (`feat`, `fix`, `docs`, `test`). Keep unrelated changes in separate commits.

## Documentation

The documentation site is `site/` (Astro Starlight): the user guide lives in `site/src/content/docs/guide/`, and the developer docs section renders `docs/` (except `docs/design/` and `docs/marketing/`). A page that moves gets its old path in `site/redirects.mjs`. Every claim about behaviour must match the code; link or name the source when you add one.

## CI runners

Pull requests from forks run on GitHub-hosted runners: the unit gate and the full .NET suite on
`windows-latest`, the frontend checks and lint on `ubuntu-latest`, and the E2E smoke specs on
`windows-latest` and `macos-latest`. Integration tests that need WSL, the Docker SSH fixtures or a
live remote report as skipped there, not passed. The full Playwright suite needs WSL and the
Docker fixtures; a maintainer runs it from the Actions tab once your change looks ready.

The Windows jobs of a merge batch (`merge-batch.yml`) run on GitHub-hosted `windows-2025`, so a batch
waits for none of our Windows machines. To send them back to ours, for example while GitHub's are down:
`gh variable set MERGE_BATCH_WINDOWS --body own`; `gh variable delete MERGE_BATCH_WINDOWS` undoes it.
Either one counts for jobs that start after it. The batch's `test (linux integration)` runs on hosted
`ubuntu-24.04` and has a switch of its own, `MERGE_BATCH_LINUX`, which works the same way.

Other pushes, tags and pull requests from branches of this repository run on the project's self-hosted
runners. Two things keep a fork off those machines, and neither depends on the workflow files,
which a fork's pull request can edit:

- Every self-hosted runner runs `scripts/ci/runner-guard/job-started.{ps1,sh}` as its job-started
  hook, which fails any job whose event comes from a fork. Install a copy kept outside the
  runner's work directory, as the script header describes; `pwsh scripts/ci/runner-guard/test.ps1`
  tests it.
- Workflows from outside contributors wait for a maintainer's approval before they run.

The `runs-on:` expressions in `.github/workflows/` send an honest fork pull request to hosted
runners so it works. They do not stop a dishonest one.

Self-hosted Linux jobs ask for the `buildhost3` label only when they need what those runners have:
the shared test services, or their speed (`test (linux integration)` outside a merge batch).

Every job that needs no machine of ours runs on `ubuntu-latest` for every event: the `changes` jobs, the
lints, the installer checks, `frontend`, the models, the tree scans and the docs site. A public repository's
hosted minutes are free, and a hosted runner starts in seconds. On our Linux runners they queued behind long
jobs and the job-started hook's admission wait: `changes` waited up to 47 minutes, and `frontend`, which every
pull request needs before it can merge, held up about twenty at once.

Releases (`release.yml`) publish only for a `v*` tag pushed to this repository; a manual
`workflow_dispatch` is a dry run that publishes nothing. Publishing happens in the `release`
environment, which holds the update-signing key and the releases-repo token and requires a
reviewer's approval. The builds before it hold no secrets while code signing is off (`docs/release/signing.md`).
