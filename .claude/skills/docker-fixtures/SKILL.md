---
name: docker-fixtures
description: Manage the Docker test fixtures (SSH auth-matrix containers + PTY container) — start, verify, tear down, troubleshoot. Use when E2E tests need SSH/PTY fixtures, a fixture port doesn't respond, docker seems "not installed", or you need to know which container/port covers which auth or deployment path.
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

## Fixture scripts (source of truth)

| Script | Purpose |
|---|---|
| `tests/playwright/fixtures/ssh/setup.sh` | Build + start ALL SSH containers, generate missing test keys, deploy workspace server, install `~/.ssh/config` aliases |
| `tests/playwright/fixtures/ssh/check.sh` | Health-check the SSH fixtures |
| `tests/playwright/fixtures/ssh/teardown.sh` | Stop/remove SSH containers |
| `tests/playwright/fixtures/docker/setup.sh` | Build + start the PTY fixture (`beagleterm-docker-fixture`) |
| `tests/playwright/fixtures/docker/check.sh` / `teardown.sh` | Health-check / stop the PTY fixture |
| `tests/playwright/global-setup.ts` | Auto-runs the setups before a Playwright run; failure does NOT abort — tests then skip/fail per fixture-presence |

Run them from Git Bash (they are bash; they self-delegate to WSL on Windows):

```bash
bash tests/playwright/fixtures/ssh/setup.sh
bash tests/playwright/fixtures/ssh/check.sh
```

## SSH container topology

One image, eight containers, parameterized by `AUTH_MODE` / `INSTALL_DOTNET` build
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

- **Port 2232, not 2222**, for the primary fixture: on some dev hosts a netsh
  portproxy or other service squats `0.0.0.0:2222` and silently shadows the
  container.
- SSH config aliases (installed by setup.sh into `~/.ssh/config`) match the
  container names: `beagle-test-ssh` → 2232, `beagle-test-ssh-password` → 2223, etc.
- Test keys live in `tests/playwright/fixtures/ssh/` (`test_key`, `test_key_ed25519`,
  `test_key_ecdsa`, `test_key_passphrase`); setup.sh regenerates missing ones.
- FD vs SC deploy paths and the dotnet probe are specified in
  `.claude/rules/deployment-topology.md` — never mix the two binaries; the probe
  (`IsDotNetCompatible`) is the only decision point.

## Verify / troubleshoot

```powershell
# Are the containers up? (PowerShell, Windows host)
wsl docker ps --format "{{.Names}}`t{{.Status}}"

# Is a port reachable from Windows?
Test-NetConnection localhost -Port 2232

# Raw auth check against the primary fixture (Git Bash)
ssh -i tests/playwright/fixtures/ssh/test_key -p 2232 -o StrictHostKeyChecking=no testuser@localhost echo OK
```

Failure decision tree:

1. **`docker: command not recognized`** on Windows → expected; prefix with `wsl `.
2. **Container missing** → `bash tests/playwright/fixtures/ssh/setup.sh` (builds are
   cached; first build is slow).
3. **Port unreachable but container running** → check for a Windows portproxy squatting
   the port (`netsh interface portproxy show all`); the 2222→2232 move exists for this.
4. **Raw ssh works but the app's workspace connect hangs** → not a fixture problem;
   that is the backend SSH bridge (see worktrack task `01KXK11SZG3Y3DPK202TR42AF8`).
   Baseline-check with `ssh-pty.spec.ts` before blaming the fixture.
5. **Stale workspace-server binary in a container** → re-run setup.sh (it redeploys),
   or rebuild after `scripts/build.sh` refreshed `session-server/linux-x64*`.

## Rules of engagement

- Tests must **fail, not skip**, when a fixture is present but the channel errors;
  visibly skip (`test.skip` / `Skip.If`) only when the fixture itself is absent —
  `.claude/rules/e2e-test-requirements.md`.
- Never `wsl --shutdown` to "reset Docker" — it kills every WSL workload on the box.
  Use the teardown scripts or `wsl docker restart <name>`.
- New fixture containers: declare auth mode, dotnet presence, and FD/SC binary path
  explicitly in the compose file comment and in the topology tables (here and in
  `deployment-topology.md`).
