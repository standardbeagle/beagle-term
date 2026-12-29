# Beagle Terminal — Playwright E2E Tests

End-to-end tests that run Chromium against the Vite dev server (`localhost:5273`) with the C# backend in `--dev-server` mode (`localhost:5280`).

## Prerequisites

- **Windows or Linux**. On Linux, specs tagged `// e2e: linux` or `// e2e: linux and windows: <why>` on their first line are known to run.
- **pnpm** — package manager
- **PowerShell 7** (`pwsh`): starts the test backend
- **.NET 10 SDK** — to build and run the C# backend

### Optional: WSL Testing

For WSL connection tests, you need:
- **WSL 2** installed with at least one distro (Ubuntu is the default)
- **PowerShell Core** installed in WSL: `wsl sudo apt-get install -y powershell`

Verify WSL setup:
```powershell
wsl -l -v              # List installed WSL distros
wsl which pwsh         # Verify PowerShell Core is available
```

### Optional: SSH Connection Testing

For SSH/workspace connection tests, a Docker-based SSH fixture is provided:

**Requirements:**
- **Docker** — for running the SSH server container
- **sshpass** — for password-based SSH in tests (Linux: `sudo apt-get install sshpass`)

**Setup the SSH fixture:**
```bash
cd tests/playwright/fixtures/ssh
./setup.sh
```

This starts ten SSH containers, one per login or host case (key, password, passphrase, a host without .NET, and so on). The main container has:
- **Host:** `localhost:2232`
- **User:** `testuser`
- **Password:** `testpass`
- **PowerShell Core** installed for remote PS execution tests

The fixture uses a deterministic repository-owned server host key and writes its
client config and `known_hosts` only to `tests/playwright/.ssh-test-state/`
(gitignored). It never reads or modifies user or system SSH config/known-host files.

**Verify the fixture from Windows PowerShell:**
```powershell
ssh -F ..\..\.ssh-test-state\config.windows beagle-test-ssh
# Password: testpass
pwsh --version  # Verify PowerShell is available
```

**Teardown (stop the fixture):**
```bash
cd tests/playwright/fixtures/ssh
./teardown.sh
```

The fixture will be automatically skipped in tests if not available.

## Setup

```powershell
cd tests/playwright
pnpm install            # install @playwright/test
pnpm run install        # install Chromium browser
```

## Running Tests

### Dev mode (recommended for iteration)

Start both servers manually from the repo root first:

```powershell
# Terminal 1: backend
pwsh -NoProfile -File scripts/start-backend-e2e.ps1

# Terminal 2: frontend
pnpm --dir src/BeagleTerm.Frontend dev --host 127.0.0.1
```

`start-backend-e2e.ps1` uses its own instance named `e2e`, with its own database, session server, and logs.

> **Warning:** Do not test against a backend started with a bare `dotnet run`. It uses the installed app's instance, and the tests end every session on the backend they drive.

For SSH fixture tests, you do not need to set anything manually. `start-backend-e2e.ps1` already points the backend at the SSH config and known hosts in `tests/playwright/.ssh-test-state/`. Playwright does the same for the backend it starts in CI mode.

Then run tests (servers are reused, no rebuild):

```powershell
cd tests/playwright
pnpm test               # headless
pnpm test:headed        # watch the browser
pnpm test:ui            # interactive Playwright UI
```

### CI mode

Set `CI=true` — Playwright starts both servers automatically:

```powershell
$env:CI = "true"
pnpm test
```

Note: the first CI run is slow (~2 min) because `dotnet run` triggers a full build.

### Popular terminal programs (on demand)

yazi, chafa, Neovim, fzf, btop and others, in a real BeagleTerm terminal on Linux. `pnpm test` does not run these:

```bash
cli-apps/setup.sh              # installs the programs, once
CI=true pnpm test:cli-apps
```

What each program does in BeagleTerm, and what does not work yet: [cli-apps/README.md](cli-apps/README.md).

## Viewing Reports

```powershell
pnpm exec playwright show-report
```

## What's Tested

`tests/` holds more than 270 spec files, one per feature. The table below shows two basic specs to read first.

| Spec | What it verifies |
|------|-----------------|
| `smoke.spec.ts` | App loads, WebSocket connects, input visible with correct placeholder and title |
| `execute.spec.ts` | `Write-Output` echoes text; `$PSVersionTable` returns a numeric major version |

## Key Selectors

| Element | Selector |
|---------|----------|
| Command input | `.command-input textarea` |
| Command prompt | `.command-input .prompt` |
| Output blocks | `.output-block` |
| Status bar | `.status-bar` |
| Status buttons | `.status-btn` |

## Adding Tests

1. Create a new `tests/*.spec.ts` file.
2. Use `page.locator('.command-input textarea')` to interact with the shell input.
3. Use `page.locator('.output-block')` to assert command output.
4. Add a `beforeEach` that waits for the textarea to be enabled — this ensures the app is fully initialized and any previous command has completed.
