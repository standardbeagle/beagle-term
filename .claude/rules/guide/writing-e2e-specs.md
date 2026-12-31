---
paths:
  - "src/BeagleTerm.SessionServer/ProcessTitle.cs"
  - "tests/playwright/tests/**"
  - "tests/playwright/fixtures/**"
---

# Writing E2E specs

**Every spec says where it runs, on its own first line.** `// e2e: linux` specs (platform-neutral UI and
daemon behaviour, and the SSH/Docker specs, whose fixtures are Linux containers) run per change on the Linux
fleet runners; `// e2e: windows: <why>` specs (WSL, ConPTY, a `win32` branch, the local Windows shell) run on
the Windows E2E boxes, which can run everything and do nightly. `// e2e: linux and windows: <why>` specs take
another way on Windows (a `.cmd` program, `bctl.exe`): they run per change on Linux, and nightly on both. Off Windows, `tman e2e` hands over to
`scripts/run-e2e-linux.ps1`, which runs only the linux tier, on its own ports and app directories. Runs from
separate checkouts go side by side on one machine, each on the first free instance of `e2e`, `e2e-w1`, `e2e-w2` and
`e2e-w3`; two runs in one checkout take turns. So a spec takes a free port (`freePort`, `fixtures/phone-network.ts`),
never a fixed or random one, and ends only processes it started. Specs that need the Docker fixtures run in batches
of their own, because those are one set per machine. Give a new spec that line. Fast Checks (`node tests/playwright/scripts/check-e2e-platforms.mjs`)
fails a spec without it, a malformed one, or a `linux` spec that drives WSL. dev-setup's
`bt-e2e --where auto` splits a run by these lines.
**A green run whose fixtures were not up is not a full verdict.** When Docker does not answer in WSL the SSH and
Docker-PTY specs skip, and the run can still exit 0: that was 134 of 148 runs on the Windows E2E boxes in one week
(2026-12-05..12). `run.json` records `fixtures`, and the run's last line says `FIXTURES <state>` unless they were
up; report such a run as "SSH/Docker specs not run". Fixtures are therefore **required by default**: a run whose
specs need them (any spec naming `checkSshFixture`, `checkDockerFixture`, `checkNoDotnetFixture`, `beagle-test-ssh`
or `docker://` — a full run always does) stops with exit 2 and a message saying why when `wsl.exe docker info` does
not answer, when fixture setup fails, or when `BEAGLE_SKIP_FIXTURE_SETUP=true` and they are not up.
`BEAGLE_E2E_REQUIRE_FIXTURES=0` is the opt-out for a local run on a machine without Docker in WSL (the specs skip and
the FIXTURES line says so); `=1` requires them even for a subset that does not need them. What took the Windows
E2E boxes' fixtures down was WSL, not Docker: those boxes have no interactive logon and are reached over a de-elevated
ssh token, and a WSL VM started that way gave non-elevated launches no C: (drvfs) mount — first every non-elevated
`wsl.exe` timed out (`Wsl/Service/0x8007274c`, the VM's `dmesg` saying `Non-Admin namespace has not been initialized`),
then, after a WSL restart, launches worked but `wslpath` could not reach the checkout — while elevated launches kept
`/mnt/c` and Docker throughout. The box runner therefore runs the box script elevated. Diagnose with
`grep ' /mnt/c ' /proc/self/mounts` from a plain `wsl.exe`, not from an ssh session into the VM.

**A remote session is not ready when the textarea first says "Enter command".** With
`?auto-session=wsl://…` the restored Desktop 1 comes up on its LOCAL session first and the remote
connect rebinds the process when it lands (measured: local ready at +0.5s, WSL bound at +13s). A
command typed in that window runs on the local shell, its completion is dropped by the rebind,
and the desktop sits at "Running..." until the test times out — which reads as "ls hangs on WSL".
`waitForSession` / `addDesktop` therefore wait for the tab's connection badge (`.connection-badge`,
absent for a local session) before accepting the placeholder, and widen the running test or hook
to the cold-connect budget for remote URIs (a first connect after a rebuild deploys the payload and
cold-starts the daemon; 30s default hook timeouts failed the first WSL spec of every run).

**A `pkill -f` pattern must not match its own `sh -c`.** The daemon-reset in the deployment specs
was `pkill -f workspace-server.--daemon; pkill -f SessionServer.dll.--daemon`: the first pattern
matched the wrapper shell whose command line contained it, killed the shell, and the second pkill
never ran — the daemon survived, no redeploy happened, and the "version file is written" tests
read MISSING for a reason that had nothing to do with deployment. Use the bracket form
(`'[S]essionServer.dll --daemon'`), which the literal `[S]` in the shell's cmdline does not match;
`WslConnection` does this for the same reason, and scopes it to ONE instance by matching the
install directory (`'[.]beagle-term-dev/workspace-server --daemon'`, `RemoteHostLayout.KillOrphanDaemonsScript`)
— a bare `[w]orkspace-server` pattern stopped every instance's daemon on the host. The version marker is the LAST thing the
deploy chain writes and a connect can be answered from the shared session manager's reconnect
while the deploy still runs beside it, so those tests poll for the marker rather than read it once.

**On Linux the daemon's process name is `beagle-sessiond`, and the `--attach` relay's is `beagle-attach`**
(`ProcessTitle`, `prctl(PR_SET_NAME)` on the main thread at each mode's start, before its first await). The executable's
name was `dotnet` for the FD payload, and that is the name a build host's earlyoom `--prefer`s: on
2026-12-11 it was killed with the builds, and every terminal it held went with it. Only `comm` changes.
The command line and `/proc/<pid>/exe` are the same, so every `pkill -f` / `pgrep -f` above still
matches. A matcher on the name (`pkill dotnet`, `pgrep -x workspace-server`) no longer finds the
daemon, and nothing may be written that way. A SIGTERM is logged to `server.log` with the host's
memory at that moment, and boot logs `oom_score_adj`. The adj is inherited (0 under SSH), and an
unprivileged daemon cannot lower it.
