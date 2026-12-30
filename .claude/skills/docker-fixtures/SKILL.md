---
name: docker-fixtures
description: Manage the Docker test fixtures (SSH auth-matrix containers + PTY container) — their per-run lifecycle, verify, tear down, troubleshoot. Use when E2E or SSH integration tests need SSH/PTY fixtures, beagleterm-* containers are left running, a fixture port doesn't respond, docker seems "not installed", or you need to know which container/port covers which auth or deployment path.
---

# Docker Test Fixtures

BeagleTerm's E2E and integration tests use Docker containers as SSH servers and PTY
hosts. **On Windows, Docker runs inside WSL** — there is no `docker` on the Windows
PATH. Every fixture script detects MINGW/MSYS and delegates via `wsl docker …` /
`wsl -e bash -c "cd /mnt<dir> && docker compose …"`. Follow the same pattern:

```powershell
wsl docker ps --format "{{.Names}} {{.Status}}"     # from PowerShell
```

```bash
wsl docker ps        # from Git Bash (or just `docker ps` inside WSL)
```

## Lifecycle: one run owns the fixtures, and they die with it

Fixture containers are never long-lived and never reused across runs. Each one runs a
SessionServer daemon; standing fixtures used to pile up (nine found running 13 min to 2 h after
their runs, pushing the box toward memory exhaustion).

- **Created by the run that needs them**, labelled `tman.run=<TMAN_RUN_ID>` (every service in
  both `docker-compose.yml` files: `labels: { tman.run: "${TMAN_RUN_ID:-}" }`).
- **Removed by that run when it ends**: `scripts/run-e2e.ps1`'s `finally` (full run),
  Playwright's global teardown (the function `global-setup.ts` returns; targeted `e2e1` runs and
  direct playwright runs), `scripts/with-fixtures.ps1`'s `finally` (`tman integration`, `tman fixtures`).
- **Reaped by tman** when the labelled run is no longer live (`docker rm -f -v`): the backstop for a
  run killed before its own teardown.
- **TMAN_RUN_ID must reach WSL.** Docker runs there, and a Windows env var crosses only when
  `WSLENV` names it. The PowerShell entry points call `Enable-TmanRunIdInWsl`
  (`scripts/docker-fixtures.ps1`), `global-setup.ts` sets `WSLENV` for its `wsl` calls, and
  `lifecycle.sh` exports it for Git Bash callers. Without it the label is empty and nothing reaps.
- **Only one run can hold them** (names and ports are fixed). `setup.sh` (via
  `tests/playwright/fixtures/lifecycle.sh` `claim_fixtures`) reuses containers only when this run
  already owns them all and they are running. It waits for containers owned by a run that is still
  live, up to `BEAGLE_FIXTURE_WAIT_MIN` (30) minutes; then it fails. Anything else (a dead run's,
  unlabelled, half-down) it removes and recreates.
- Start-up is kept fast: images are rebuilt only when the fixture directory changes (build stamp),
  and the workspace-server payload is copied into *created, not yet started* containers, so no
  restart is needed (the entrypoint fixes ownership and the exec bit at first start).

**Always run fixture-using tests through tman** — that is what gives the containers an owner:

| Entry point | Fixtures | Owner / teardown |
|---|---|---|
| `tman e2e` | SSH + PTY, once per run | run-e2e.ps1 `finally` |
| `tman e2e1 <spec>` | SSH + PTY | Playwright global teardown |
| `tman integration` | SSH | with-fixtures.ps1 `finally` (runs `Category=SshIntegration`) |
| `tman fixtures` | SSH + PTY, held | with-fixtures.ps1 until `tman kill fixtures` (then tman reaps) |

The xUnit SSH tests (`[Collection("SshFixture")]`) only probe the ports and skip when closed, so
`tman gate` / `tman test` skip them. Run them with `tman integration`.

Never start fixtures with a bare `setup.sh` / `docker compose up` and walk away. If you must
(debugging the scripts), end with `teardown.sh`. Leftovers: check `tman ls` and for running
playwright/dotnet-test processes, then `bash tests/playwright/fixtures/ssh/teardown.sh --any` and
`bash tests/playwright/fixtures/docker/teardown.sh --any` (only `beagleterm-*` containers are touched).

## Fixture scripts (source of truth)

| Script | Purpose |
|---|---|
| `tests/playwright/fixtures/lifecycle.sh` | Shared, sourced: run ownership (`claim_fixtures`, `release_fixtures`), WSLENV, docker-in-WSL helpers |
| `tests/playwright/fixtures/ssh/setup.sh` | Claim, build (if changed), create ALL SSH containers for this run, deploy workspace server, start; write isolated SSH client state (`.ssh-test-state/`) |
| `tests/playwright/fixtures/ssh/check.sh` | Health-check the SSH fixtures |
| `tests/playwright/fixtures/ssh/teardown.sh` | Remove this run's SSH containers (`--any`: all of them; `--purge`: also the client state) |
| `tests/playwright/fixtures/docker/setup.sh` | Claim and start the PTY fixture (`beagleterm-docker-fixture`) for this run |
| `tests/playwright/fixtures/docker/check.sh` / `teardown.sh` | Health-check / remove the PTY fixture (`--any` as above) |
| `tests/playwright/global-setup.ts` | Sets the fixtures up for a playwright process (unless `BEAGLE_SKIP_FIXTURE_SETUP`) and returns the teardown; setup failure does NOT abort — tests then skip/fail per fixture-presence |
| `scripts/docker-fixtures.ps1` / `scripts/with-fixtures.ps1` | PowerShell side: WSLENV, run a fixture script in WSL, wrap a command in setup/teardown |

The scripts are bash and self-delegate to WSL from Git Bash, but run them through the tman entry
points above rather than by hand.

## SSH container topology

Two images, eleven containers, parameterized by `AUTH_MODE` / `INSTALL_DOTNET` build
args (`tests/playwright/fixtures/ssh/docker-compose.yml`):

| Port | Container | Auth | .NET | Server binary | Covers |
|---|---|---|---|---|---|
| 2232 | `beagleterm-ssh-fixture` | RSA key | yes | linux-x64-fd (FD) | primary fixture; FD deploy path |
| 2223 | `beagleterm-ssh-password` | password only | yes | FD | password prompt flow |
| 2224 | `beagleterm-ssh-multiauth` | key + password | yes | FD | auth negotiation |
| 2225 | `beagleterm-ssh-noserver` | RSA key | yes | none | raw SSH, no remote service |
| 2226 | `beagleterm-ssh-ed25519` | ED25519 key | yes | FD | key-type coverage |
| 2227 | `beagleterm-ssh-ecdsa` | ECDSA key | yes | FD | key-type coverage |
| 2228 | `beagleterm-ssh-passphrase` | passphrase RSA key | yes | FD | key-decrypt prompt |
| 2229 | `beagleterm-ssh-nodotnet` | RSA key | **no** | linux-x64 (SC) | self-contained deploy path |
| 2230 | `beagleterm-ssh-stock` | RSA key | **no** | none | first connect to a stock Ubuntu 26.04 (no ICU) |
| 2231 | `beagleterm-ssh-away` | RSA key | yes | FD | a host that goes away and comes back; only `answer-away-host.spec.ts` uses it |
| 2233 | `beagleterm-ssh-mosh` | RSA key | **no** | none | Mosh to a stock `mosh-server` (UDP 60001-60010; `Dockerfile.mosh`); only `mosh.spec.ts` uses it |

- **Port 2232, not 2222**, for the primary fixture: on some dev hosts a netsh
  portproxy or other service squats `0.0.0.0:2222` and silently shadows the
  container.
- SSH config aliases (setup.sh writes them to `tests/playwright/.ssh-test-state/`, never to
  `~/.ssh/config`) match the container names: the primary
  fixture is `beagle-test-ssh`, every other `beagleterm-ssh-<x>` is `beagle-test-ssh-<x>`.
- Test keys live in `tests/playwright/fixtures/ssh/` (`test_key`, `test_key_ed25519`,
  `test_key_ecdsa`, `test_key_passphrase`); setup.sh regenerates missing ones.
- FD vs SC deploy paths and the dotnet probe are specified in
  `.claude/rules/deployment-topology.md` — never mix the two binaries; the probe
  (`IsDotNetCompatible`) is the only decision point.

## Verify / troubleshoot

```powershell
# Are the containers up, and which run owns them? (PowerShell, Windows host)
wsl docker ps --filter label=tman.run --format "{{.Names}}`t{{.Status}}`t{{.Label \"tman.run\"}}"

# Is a port reachable from Windows?
Test-NetConnection localhost -Port 2232

# Raw auth check against the primary fixture (Git Bash)
ssh -i tests/playwright/fixtures/ssh/test_key -p 2232 -o StrictHostKeyChecking=no testuser@localhost echo OK
```

Failure decision tree:

1. **`docker: command not recognized`** on Windows → expected; prefix with `wsl `.
2. **Container missing** → expected between runs; the run that needs it creates it
   (`tman e2e1 …`, `tman integration`, or `tman fixtures` to hold them). Builds are cached.
3. **Port unreachable but container running** → check for a Windows portproxy squatting
   the port (`netsh interface portproxy show all`); the 2222→2232 move exists for this.
4. **Raw ssh works but the app's workspace connect hangs** → not a fixture problem;
   that is the backend SSH bridge (see worktrack task `01KXK11SZG3Y3DPK202TR42AF8`).
   Baseline-check with `ssh-pty.spec.ts` before blaming the fixture.
5. **Stale workspace-server binary in a container** → every run deploys afresh; rebuild
   (`scripts/build.sh` refreshes `session-server/linux-x64*`) and run again.
6. **setup.sh waits "Fixtures in use by live tman run(s)"** → another run owns them. Wait, or
   end that run (`tman kill <id>`) if it is yours.
7. **beagleterm-* containers with no live owner** → a run died before teardown and tman has not
   reaped yet (or the label was empty: the run was not under tman). Remove with `teardown.sh --any`
   after checking `tman ls`.

## Rules of engagement

- Tests must **fail, not skip**, when a fixture is present but the channel errors;
  visibly skip (`test.skip` / `Skip.If`) only when the fixture itself is absent —
  `.claude/rules/e2e-test-requirements.md`.
- Never `wsl --shutdown` to "reset Docker" — it kills every WSL workload on the box.
  Use the teardown scripts. Never touch containers that are not `beagleterm-*`.
- No fixture may outlive its run. New fixture containers get the `tman.run` label, a name in
  their fixture's teardown list, and a setup that calls `claim_fixtures`.
- Publish every fixture port on `127.0.0.1` (`"127.0.0.1:2232:22"`): without an address docker opens it to the whole
  network, and the fixtures' logins are public. `FixturePortBindingInvariantTests` checks it.
- New fixture containers: declare auth mode, dotnet presence, and FD/SC binary path
  explicitly in the compose file comment and in the topology table above. It is the only copy: the
  rule files point here.
