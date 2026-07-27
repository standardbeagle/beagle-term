# Beagle Terminal — Playwright E2E Tests

End-to-end tests that run Chromium against the Vite dev server (`localhost:5273`) with the C# backend in `--dev-server` mode (`localhost:5280`).

## Prerequisites

- **Windows** (WebView2 / PowerShell SDK requirement)
- **pnpm** — package manager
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

This starts an OpenSSH server container with:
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

Start both servers manually first:

```powershell
# Terminal 1 — backend (from repo root)
dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5280

# Terminal 2 — frontend (from src/BeagleTerm.Frontend)
pnpm dev
```

For SSH fixture tests, opt the manually-started backend into the isolated state:

```powershell
$env:BEAGLETERM_SSH_CONFIG = (Resolve-Path tests/playwright/.ssh-test-state/config.windows)
$env:BEAGLETERM_SSH_KNOWN_HOSTS = (Resolve-Path tests/playwright/.ssh-test-state/known_hosts)
dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5280
```

CI-mode Playwright supplies these variables to its backend web server automatically.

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

## Viewing Reports

```powershell
pnpm exec playwright show-report
```

## What's Tested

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
