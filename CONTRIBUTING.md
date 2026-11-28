# Contributing

## Set up

You need the .NET 10 SDK, Node with pnpm, PowerShell 7, and the `tman` task runner. Docker (inside WSL) is needed only for the SSH and PTY end-to-end fixtures.

Run builds and tests through `tman`, not raw `dotnet test` or `pnpm dev`. Every `tman` call cleans up orphaned daemons and dev servers, which otherwise cause DLL lock failures and port 5280 collisions.

```powershell
tman gate        # build plus the unit test gate (about a minute of tests)
tman check       # svelte-check
tman vitest      # frontend unit tests
tman affected    # unit tests that mention what you changed
tman e2e1 tests/pty.spec.ts   # one Playwright spec (dev servers must be up)
```

## Before you open a pull request

1. `tman gate` passes.
2. A change to connection, WSL, SSH, or bridge behaviour has an end-to-end test; unit tests alone are not enough there.
3. New SSH, WSL, or remoting tests never skip silently. Use `[SkippableFact]` with `Skip.If(...)` and a reason.
4. Tests never construct `SessionStore()` without a store; use `TempStore.Create()`.
5. Event subscriptions on long-lived publishers go through `EventSubscriptionTracker`.

`AGENTS.md` describes the architecture and the invariants behind these rules, and `.claude/rules/` holds one short note per invariant. Read the one that matches the area you are changing.

## Commits

Use conventional commit prefixes (`feat`, `fix`, `docs`, `test`). Keep unrelated changes in separate commits.

## Documentation

The user guide lives in `site/guide/` (Astro Starlight); the developer docs site in `site/devdocs/` (Docusaurus) renders `docs/`. Every claim about behaviour must match the code; link or name the source when you add one.
