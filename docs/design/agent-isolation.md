# Agent isolation: a sandbox that stays out of the way

Status: proposal, 2026-12-14. Nothing here is built. The decisions in [§12](#12-decisions-for-the-user) are open.

The "BeagleTerm reviews" permission level checks what an agent **asks** to do. It cannot see what the agent or a
command does without asking. This document covers the other half: limiting what an agent process, and everything
it starts, can touch.

## 1. Short version

**Build one on/off switch, "Sandbox", next to the permission level.** It wraps the agent the user already has, in
the folder it is already in, using only what the operating system provides.

| | Windows 11 | Linux and WSL | macOS |
|---|---|---|---|
| Mechanism | MXC process container (Windows' own, GA since October 2026), shipped inside BeagleTerm | Landlock, plus a small socket broker in BeagleTerm's launcher | Seatbelt |
| Install / admin | none / none | none / none | none / none |
| Added to a command's start (measured) | about 0.24 s | under 0.001 s | not measured |
| Added to a build (measured) | none we could separate from noise | none | not measured |
| Too old for it | Windows 10, or Windows 11 before the August 2026 update | no Landlock in the kernel | before macOS 15 |

- **What it does.** The agent can write the project, its own state and the tool caches. It can read the rest, except
  credentials, shell history and BeagleTerm's own data. It cannot change other files or use other programs' sockets
  (Docker, systemd) to get around that.
- **What it does not do.** With the internet on, an agent can still send out anything it can read. A poisoned project
  file can still do harm when *you* run it later. [§9](#9-gaps-that-remain) lists the gaps.
- **Allow all turns the sandbox on** where it is available.
- **Undo instead of a second folder.** BeagleTerm records a checkpoint before each agent turn (about 40 ms), so
  a turn's edits can be reviewed and undone in the real folder.
- **No container engine, image, VM or second distro** in the default design.
- **One fix comes first on any route:** BeagleTerm itself reads files, writes files and opens terminals for agents.
  Unless those follow the same policy, the sandbox has a door in it ([§7](#7-doors-beagleterm-must-close-itself)).

## 2. The bar

An option is judged on these before its security is discussed:

1. It wraps the user's existing tools, in place, on their real paths.
2. It adds well under a second to a command's start and no measurable slowdown to a build.
3. It needs nothing installed and no admin rights.
4. On or off is one click. When it blocks something it says exactly what, with "Allow this" beside it.
5. Where it cannot run, it says so and steps aside. It never half-works.

### Why devcontainers fail it, and how this design avoids each cause

| What hurts in a devcontainer | Cause | Here |
|---|---|---|
| Slow first start, rebuilds after a config change | an image has to be built or pulled | no image; a policy is a list of paths made at launch |
| Slow file access, above all on Windows | the project crosses a bind mount between two file systems | same files, same file system, no mount |
| File watching misses changes | change events do not cross that mount reliably | native events (checked on both systems, §4) |
| Tools missing or at another version | a second toolchain lives in the image | the user's own `PATH` |
| Git sign-in and signing break | another home folder, without your config or agent | real home and global git config; sign-in goes through a broker (§6.3) |
| Paths in errors and debuggers do not match | the project is mounted somewhere else | real paths |
| Nothing works when the engine is down | a service must be running | no service |

## 3. Options against the bar

"Blocks" describes the mechanism's reach, not a promise that there are no bugs. Everything below except a VM shares
the host's kernel, so a kernel bug can defeat it.

### Kept

| Option | Blocks | Does not block | Install / admin | Ordinary dev work | Corporate IT |
|---|---|---|---|---|---|
| **MXC process container** (Windows 11; SDK 1.2.0, 2026-12-05) | file reads and writes outside the policy, registry writes, outbound network (by address), other windows and clipboard, starting WSL | what the policy allows; sites by name | none / none | git, npm, dotnet, Node, PowerShell work in place; shell-script git hooks do not (§4.1) | Microsoft's own mechanism; Intune control is in private preview |
| **Landlock + socket broker** (Linux 5.13+, WSL) | file reads and writes outside the policy, signals and debugging of outside processes, local sockets (broker, or the kernel from ABI 9) | `stat` and `chmod` on paths outside, process listing; agents that bring their own bubblewrap sandbox (§5) | none / none | everything tried works (§4.2) | nothing to approve; kernel feature |
| **Seatbelt** (macOS 15+) | files, network, system services | same class of limits | none / none | used by most agent CLIs | Apple calls the command deprecated and unsupported for this use, yet offers no replacement |
| **Job Objects, systemd scopes** (what we already use) | runaway CPU and memory; leftover processes | **nothing else: no files, network or secrets** | none / none | unaffected | unremarkable |
| **The agents' own sandboxes** | their shell commands | their file tools, MCP servers and hooks; often credentials | varies | good | familiar |
| **Git checkpoints** | nothing; they undo | changes outside the repository | none / none | unaffected | unremarkable |

### Offered only as a deliberate choice for untrusted code

| Option | Why it is not the default |
|---|---|
| **Windows session container** (MXC `isolation_session`) | Runs as a separate Windows account, so it is not your profile or tools; cannot limit the network at all; Windows may leave it switched off on a supported build |
| **WSL containers** (`wslc`, GA 2026-09-29) | Needs WSL 3 and an image; Linux tools only. Best "strong" choice on Windows, with Intune on/off and a registry allow-list |
| **Windows Sandbox** | Admin and a reboot to enable; not on Home; a blank desktop without your tools; one at a time |
| **MicroVMs** (MXC NVX; Firecracker 1.18, libkrun 1.19.8, Kata 4.4; Docker Sandboxes) | Strongest boundary, but an image, a guest toolchain and hardware virtualisation. NVX is experimental and needs an admin-enabled feature; Docker Sandboxes needs its own CLI and sign-in |

### Dropped

| Option | Fails because |
|---|---|
| Devcontainers, Docker, rootless Podman 6.2 | image, engine, second toolchain (§2) |
| bubblewrap 0.13 as *our* mechanism | a package to install; some Ubuntu versions also need an administrator's AppArmor profile before it runs. Fast and good where present, so it stays a fallback and powers the agents' own sandboxes |
| `unshare` / raw user namespaces | Ubuntu has restricted them for unprivileged programs since 23.10 |
| systemd service hardening as a user | needs a user systemd session, which containers and some WSL setups lack; fast enough here (6.5 ms), but like any file-only rule it leaves the Docker and systemd sockets open unless each is hidden |
| `systemd-nspawn` | root and an image |
| gVisor | an 86 MB runtime that emulates Linux; slower system calls, and compatibility surprises with debuggers and file watching |
| seccomp alone | filters system calls, not paths; we use it only to drive the socket broker |
| Restricted token / ACL sandbox of our own | No admin, but weak network control and it rewrites permissions on the project. OpenAI built this, and now lists it as the legacy fallback behind MXC |
| Separate sandbox user accounts | admin for set-up |
| Low integrity | any low-integrity program could then write the project; OpenAI rejected it for the same reason |
| AppContainer / LPAC by hand | what MXC builds on; by hand it means permission edits on every folder a tool reads |
| Win32 app isolation | for packaged (MSIX) apps that declare their needs; a shell running arbitrary tools cannot |
| Process-isolated Windows containers | Windows container image, engine and admin; version coupling with the host |
| A WSL distro per project | a second toolchain and home; and WSL opens Windows files with the user's full rights |
| Dev Drive / ReFS clones | admin and a 50 GB volume to create. Where a project already lives on one, copies are cheap |
| overlayfs / btrfs / reflink project copies | need a mount, or a file system most users do not have (the Linux runner's ext4 cannot reflink). See §8 |

## 4. Measurements

Every probe used a planted "secret" in a scratch folder. No real credential was read. Nothing was installed and no
setting was changed on any machine.

### 4.1 Windows 11 26H2 (build 26300.10251), standard (non-elevated) rights, MXC SDK 1.2.0

**In place: the user's real profile, `PATH`, global git config and package caches.**

| Check | Result |
|---|---|
| Start a command | 15 ms plain, **253 ms** sandboxed (median of 21; p90 372 ms). With a minimal policy: 130 ms |
| `dotnet build`, small project, alternating runs | 5.3 s plain, 5.6 s sandboxed (median of 6; ranges 4.8–5.8 and 5.4–8.4). An earlier set of 5 was faster sandboxed (6.9 s against 7.3 s). No slowdown we can separate from noise; a large solution is still to be measured |
| Read the planted secret; write to the home folder | refused |
| `git init`, commit, global config; `git ls-remote` over HTTPS | work |
| `npm install`, `npm test`, Node file watching | work |
| Internet when not allowed | blocked |
| Add a program to the user's start-up registry key | refused |
| Start WSL from inside | refused |
| Permissions on the project afterwards | unchanged |

**What did not work, and matters:**

- **Git hooks written as shell scripts fail.** Git for Windows' `sh.exe` cannot start inside (seen here, and open as
  [mxc#1962](https://github.com/microsoft/mxc/issues/1962)). That covers husky and Git LFS.
- **UI must be allowed.** MXC's default blocks all window system calls, and then Node, PowerShell and .NET do not
  start at all. The profile allows UI but keeps clipboard and input injection off.
- **Tools look upwards for settings.** With only the project granted, npm and NuGet failed on files in the home
  folder. Reading the profile minus a secrets list fixed it, which is why this design does that.
- **Naming what was blocked is slow.** MXC's denial report turned a 0.25 s start into 1.5–1.7 s. It named a blocked
  write outside the project, but not a path on the explicit deny list. So it cannot be always on (§6.2).
- **Sandboxes do not nest.** Starting MXC inside MXC fails (`0x800706D9`).
- **Background children end with the command** that started them.

Limits of this test: it ran over SSH, where Windows gives a non-interactive desktop, so that logon's own temporary
desktop was opened to the sandbox first. Docker and an SSH agent were not running, and the credential store was
empty, so access to those three is **untested**.

### 4.2 Linux

Ubuntu 26.04, kernel 7.0, ext4, 4 cores, in place with the real home, `PATH` and caches. "Landlock" is a throwaway C
prototype of the proposed launcher, broker included.

| Check | Plain | Landlock + broker | bubblewrap 0.11.1 |
|---|---|---|---|
| Start a command (median of 41) | 0.3 ms | **0.9 ms** | 9.1 ms |
| `dotnet build` of BeagleTerm's session server (median of 5) | 13.1 s | **13.1 s** | 14.0 s |
| `go build -a` of `bctl` (median of 5) | 4.4 s | **4.4 s** | 4.4 s |
| Copy and search `src/` (median of 3) | 239 ms | 234 ms | 259 ms |
| 30 × `git status` (median of 3) | 132 ms | 131 ms | 191 ms |
| `npm install` and compile | works | works | works |
| git commit in a linked worktree, `git ls-remote`, file watching, attaching a debugger to its own child | work | work | work |
| Read the planted secret, list `~/.ssh`, write to home | allowed | refused | hidden or refused |
| Read another process's environment (where tokens live) | allowed | refused | refused |
| Signal an outside process | allowed | refused | allowed (process IDs were left shared) |
| **Docker socket** | reached | blocked, named | **reached** |
| **Ask systemd to read the secret** | works | blocked, named | **works** |
| Internet with it switched off | – | refused | not tried |

**The last security rows are the main lesson.** File rules alone, with Landlock or with bubblewrap set up the simple
way, looked right and were not: one `systemd-run` command started a helper *outside* the sandbox, which read the
secret. Linux 7.1's Landlock (ABI 9) can refuse such sockets itself. For older kernels the launcher intercepts
`connect` (a seccomp notification), checks the socket's real path, and makes the connection itself if it is allowed.
That closed both holes and reported each by name.

The prototype also showed where bugs hide: name resolution uses a local socket that must be allowed, and programs with
several threads needed separate handling before `curl` and `git` could connect.

**WSL.** The stock kernel (6.18) has Landlock ABI 7, and the planted secret was refused. Docker and systemd were open
there without the broker, as expected; the broker itself was not run in WSL.

### 4.3 Checkpoint

A hidden snapshot of this repository (3,970 files, tracked and new): 26–46 ms over 7 runs.

## 5. The agents' own sandboxes

| Agent | Windows | Linux / WSL2 | macOS | Default | Switch BeagleTerm could set |
|---|---|---|---|---|---|
| Claude Code 2.1.346 | none natively (use WSL2) | bubblewrap + socat | Seatbelt | off | `--settings` with `sandbox.enabled` |
| Codex CLI 0.177 | MXC; older fallbacks | bubblewrap + seccomp | Seatbelt | on | `-c sandbox_mode=…`, `prefer_mxc` |
| Antigravity (agy) 1.5.30 | AppContainer through the same Windows API | namespaces | Seatbelt | off in the CLI | `agy acp --sandbox` |
| Copilot CLI 1.0.125 | MXC | bubblewrap + slirp4netns | Seatbelt | off | `/sandbox enable`; a launch switch is not documented |
| Cursor CLI | Linux sandbox inside WSL2 | Landlock + seccomp | Seatbelt | on in its recommended mode | `sandbox.json` |
| opencode 2.5 | none | none | none | – | – ("OpenCode does not sandbox the agent") |

**Can BeagleTerm just turn these on? Useful, but not enough.**

- They cover the agent's *shell commands*. Claude Code's documentation says its file tools, hooks and MCP servers run
  outside, and that its Bash sandbox "isn't a security boundary". Copilot's file tools check policy "on a best-effort
  basis".
- Several can step outside by asking, and "allow all" answers yes.
- opencode has none, and Claude Code has none on native Windows, which is our priority.
- Each one has different defaults, so "sandboxed" would mean six different things.

**Nesting.** On Windows an inner sandbox fails to start. On Linux, bubblewrap fails inside ours, so the sandboxes of Claude Code, Codex, Copilot and agy do too; another Landlock layer (Cursor) works. An agent whose own sandbox fails may quietly run
*without* it (Claude Code's default), which is acceptable only inside ours. So there is exactly one boundary:

- Sandbox **on**: BeagleTerm's wraps the whole agent, and BeagleTerm launches the agent with its inner sandbox off,
  as Codex's documentation advises inside another boundary.
- Sandbox **off**, or ours unavailable: leave the agent's own setting alone and **show** it ("agy's own sandbox: on").

## 6. How it looks

### 6.1 Beside the permission level

Two separate controls, because they answer different questions: *who approves?* and *what can it reach?*

| Level | Sandbox | Why |
|---|---|---|
| Ask | the user's last choice; off at first | a person sees each request |
| Accept edits | the user's last choice; off at first | commands still ask |
| BeagleTerm reviews | on | the reviewer judges requests; the sandbox covers what is never asked |
| Allow all | **on**; turning it off is a separate confirmed click, badged "Allow all, no sandbox" | nobody is checking, so the boundary is the only protection |

Where a sandbox is unavailable, Allow all still works as it does today, behind that same confirmation. Removing it
would punish people on older machines.

The sandbox has two settings:

- **Project** (default): internet on, local network off.
- **Project, no internet except…** (stricter): only the agent's own service and the sites listed for the project.

A limit applies when a process starts, so the switch restarts the agent between turns and resumes the conversation
where the agent supports that. Where it does not, the switch says "from the next chat" rather than pretending.

### 6.2 When something is blocked

> **The sandbox blocked a write** to `~/.gitconfig` (npm, in "Update dependencies").
> [ Allow this file ] [ Allow once ] [ Keep blocked ] [ Turn the sandbox off ]

- The same facts go to the agent as text, so it tries another way or asks, and does not retry blindly.
- **Linux:** sockets are named live and exactly by the broker (prototyped). It can do the same for internet
  connections, and can wait for the answer. For files, BeagleTerm matches "permission denied" paths in the output
  against the policy it wrote.
- **Windows:** the same matching comes first, because it is free. If nothing matches, the card offers **Find out
  what**, which repeats the command with MXC's report on. It is offered, never automatic: repeating a command can
  have effects.
- **Never claim more than is known.** If the cause cannot be named, the card says "The sandbox may have blocked this".
- "Allow this" adds one path or site to this project's policy. BeagleTerm's own actions and the next terminal use it
  at once; an agent's internal commands get it after the same restart-and-resume. Secrets never get a bare "Allow":
  the card names what the agent would gain.
- Only a window can allow. An agent or `bctl` asking is refused, as with Allow all today.

### 6.3 Git and SSH keep working

Hiding `~/.ssh` and token files must not break `git push`.

- **SSH:** allow the SSH agent's socket, not the key files. The agent can use a key while the sandbox is open, but
  cannot copy it.
- **HTTPS:** reuse BeagleTerm's existing git credential helper from the secrets work. The first push to a host asks.
- **The AI agent's own sign-in file** must stay readable to that agent. Other agents' files are hidden.

### 6.4 When it cannot run

The switch is disabled and says why in one line: *"Needs Windows 11 with the August 2026 update (this PC: build
26100.4061)."* The check is a real test launch, not a version comparison. If a sandboxed launch fails, the chat does
not start unsandboxed on its own; it offers **Start without the sandbox**.

## 7. Doors BeagleTerm must close itself

These run in the session server, outside any wrapper. Each would undo the sandbox:

| Door | Today | Needed |
|---|---|---|
| ACP `fs/read_text_file`, `fs/write_text_file` | an absolute path is allowed; the code says it is "not a sandbox" | check the chat's policy |
| Agent commands run as BeagleTerm terminals (client terminals, in progress) | an ordinary terminal | launch with the chat's policy |
| BeagleTerm's MCP tools and `bctl` (run a command, type into a terminal) | any process with a token may ask | a process started by a sandboxed caller inherits its policy; typing into an unsandboxed terminal asks the user |
| The session server's socket key | a file readable by the user | on the secrets list; the sandbox gets only its process token |

`ProcessTokens` already tells the session server which process is asking, so the rule has one natural home: **a
caller's sandbox is inherited, and only a window can lift it.**

## 8. Project changes: undo first, copies on request

- **Checkpoint (default).** Before each turn, record the project in a hidden git reference through a temporary index.
  The user's index, branch and stash are untouched. The chat shows "12 files changed · Review · Undo turn". Ignored
  files are not recorded, and the card says so. Undo refuses to overwrite edits the user made since.
- **Work in a copy (opt-in).** A git worktree, for parallel agents or untrusted changes. It is honest to call this
  heavier: 0.23 s for this repository, at a different path, without ignored files such as `node_modules`.
  A `/claude` thread always works in one ([chat-threads.md](chat-threads.md) §3.6).
- **Overlay.** On Linux with bubblewrap this worked at the real path: edits landed in a side folder and the project was unchanged (50 ms). But it needs bubblewrap
  installed, and Windows has no equivalent, so it is not in the plan.

## 9. Gaps that remain

1. **Leaks over the internet.** With the internet on, project files and anything else readable can be sent out. The
   strict setting narrows this, but an allowed site such as a code host is still a way out.
2. **Harm that waits.** The agent can write project files that run later outside the sandbox: build scripts, tests,
   editor tasks. Git hooks and `.git/config` should be read-only, as other sandboxes make them. Build scripts cannot be.
3. **Shared tool caches.** Writable npm, NuGet and similar caches keep builds fast but let a sandboxed run alter a
   package that another project uses. The strict setting makes them read-only.
4. **Reads are a deny list.** A secret in an unusual place is readable. The alternative, listing everything tools may
   read, broke npm and NuGet in our test.
5. **Kernel bugs** defeat all of it. For hostile code use a VM.
6. **Windows sites by name.** MXC filters addresses, not names. Names need a local proxy, and some programs ignore
   proxy settings; those fail closed.
7. **Docker.** Access to the Docker socket is control of the machine, so it is blocked. Allowing it is possible, and
   the card must say that it ends the protection.
8. **The broker is security code.** It is small, but it needs its own review and tests.
9. **WSL calling Windows programs** was not tested (the test distro has no Windows drive mounted). Until it is proven
   blocked, the Linux sandbox in WSL must not be called complete.

## 10. What we reuse

| Piece | What it really isolates | Use here |
|---|---|---|
| tman `limit-mem`, `limit-cpus`, `max-cpu`: systemd scopes, Job Objects | CPU and memory of a process tree. Its Windows job is joined just after start, which its own comments call "a window, not a guarantee" | The technique, for optional limits. Start the process suspended, or let MXC's job hold it |
| tman containers | nothing; removes a finished run's labelled containers | no |
| CI runner caps | CPU, memory and leftover processes of a job | the "end everything at the close" pattern |
| Clean job environment on the runners | keeps stray variables, so some secrets, out of a job; no boundary | yes: drop token-like variables from a sandboxed agent |
| Container bookings, idle stop, parallelism caps | nothing; scheduling and housekeeping | no |
| Throwaway VMs (copy-on-write clones) | the strongest isolation we have: a separate kernel | for testing this feature against hostile programs |
| BeagleTerm PTY host, `AcpConnection.Launch` | nothing today; they start processes | the two places to wrap |
| BeagleTerm `ProcessTokens`, `UserConsent`, secrets broker | identity, approval, credentials | §6 and §7 |

**tman stays separate.** Its confinement is about fair use of a machine, and its code is tied to its run records.
BeagleTerm needs a different thing (files, sockets, network) and must work without tman. Copy the roughly 100 lines of
Job Object and scope technique if BeagleTerm adds memory limits. Do not share a library or call the tool. They
combine: a tman run inside the sandbox must not try to create a systemd scope, which needs the blocked socket, and
should report that it is already confined.

## 11. Pull requests, in order

| # | Change | Effort |
|---|---|---|
| 1 | Checkpoints: record, review, undo a turn. Useful alone, on every OS | 3–4 days |
| 2 | One policy model in the session server (project, secrets list, caches), checked by ACP file calls; no wrapper yet | 3 days |
| 3 | Windows: launcher around MXC, real-launch check, on an `/acp` agent behind a hidden setting. Includes a large-solution build and the three untested items in §4.1 | 5–7 days |
| 4 | Linux: Landlock launcher and broker in C or Go, with escape tests, including WSL calling Windows programs | 5–7 days |
| 5 | The switch, the "blocked" card, Allow, restart-and-resume; Allow all turns it on | 4–5 days |
| 6 | Inheritance for terminals, MCP tools and `bctl` (§7). **Ships with or before 5; the switch must not appear without it** | 3–4 days |
| 7 | Git and SSH brokers inside the sandbox | 2–3 days |
| 8 | Strict setting: site list through a local proxy | 4–6 days |
| 9 | macOS Seatbelt | 2–3 days |
| 10 | `/claude` chats and agents typed in a terminal | 3 days |

About six weeks for one developer to reach 7, which is the first version worth announcing.

## 12. Decisions for the user

1. **Use Microsoft's MXC on Windows, not our own sandbox?** Recommended: **yes**. It is the only option that passed
   without admin, Codex and Copilot already use it, and IT departments can manage it. Cost: about 9 MB, and no sandbox
   on Windows 10.
2. **MXC's usage reporting.** The packaged version sends Microsoft start, end, error and exit events, and no setting
   or policy turns them off. BeagleTerm's own reporting is opt-in. Recommended: **build MXC from its MIT-licensed
   source with that part left out**, which its documentation describes. The alternative is the packaged version with a
   plain notice.
3. **Allow all turns the sandbox on?** Recommended: **yes**, with "no sandbox" one confirmed click away.
4. **Sandbox on by default for Ask and Accept edits?** Recommended: **not in the first release**. Turn it on for
   everyone once real projects show it rarely gets in the way.
5. **Internet on by default?** Recommended: **yes**, with the leak stated in the switch's description. Off by default
   breaks installs, and people would switch the whole thing off.
6. **Tool caches writable by default?** Recommended: **yes** (gap 3), read-only in strict.
7. **A strong option for untrusted code?** Recommended: **later, and only as an add-on**: WSL containers on Windows,
   a VM elsewhere. It will not meet the bar, and should say so.

## 13. Sources

Checked 2026-12-14 unless dated. Web pages were read through a summarising fetcher; repository documents and release
dates were read directly.

- MXC: [repository, releases and docs](https://github.com/microsoft/mxc) (1.2.0, 2026-12-05),
  [GA announcement](https://blogs.windows.com/windowsdeveloper/2026/10/07/microsoft-execution-containers-policy-driven-containment-for-ai-agents/) (2026-10-07),
  [Ignite](https://blogs.windows.com/windowsexperience/2026/11/17/microsoft-ignite-2026-building-windows-for-the-next-era-of-work/) (2026-11-17),
  [Windows versions](https://github.com/microsoft/mxc/blob/main/docs/backends/process-container/os-version-support.md),
  [telemetry](https://github.com/microsoft/mxc/blob/main/docs/telemetry.md),
  [Intune private preview](https://www.anoopcnair.com/?p=386857) (third party, 2026-11-20)
- Windows: [WSL containers GA](https://blogs.windows.com/windowsdeveloper/2026/09/29/wsl-containers-now-generally-available/) (2026-09-29),
  [WSL for companies](https://learn.microsoft.com/en-us/windows/wsl/enterprise) (2026-06-02),
  [Windows Sandbox](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-install) (2026-03-31),
  [Dev Drive](https://learn.microsoft.com/en-us/windows/dev-drive/) (2026-11-13),
  [Windows container versions](https://learn.microsoft.com/en-us/virtualization/windowscontainers/deploy-containers/version-compatibility) (2025-09-17)
- Agents: [Codex on Windows](https://learn.chatgpt.com/docs/windows/windows-sandbox.md),
  [why OpenAI rejected the alternatives](https://openai.com/index/building-codex-windows-sandbox/) (2026-05-13),
  [Claude Code sandboxing](https://code.claude.com/docs/en/sandboxing.md) and [reference](https://code.claude.com/docs/en/sandbox-reference.md),
  [Antigravity](https://antigravity.google/docs/sandbox.md),
  [Copilot](https://docs.github.com/en/copilot/concepts/about-cloud-and-local-sandboxes),
  [Cursor](https://cursor.com/blog/agent-sandboxing),
  [opencode](https://github.com/anomalyco/opencode/blob/dev/SECURITY.md)
- Linux: [Landlock](https://docs.kernel.org/userspace-api/landlock.html) (2026-11),
  [Ubuntu's user-namespace restriction](https://discourse.ubuntu.com/t/understanding-apparmor-user-namespace-restriction/58007) (2025-03-27),
  release pages of bubblewrap 0.13.1 (2026-10-14), gVisor 20261207 (2026-12-12), Podman 6.2.1 (2026-11-24),
  Firecracker 1.18.0 (2026-11-09), libkrun 1.19.8 (2026-11-06), Kata 4.4.0 (2026-11-17)
- macOS: [Apple on `sandbox-exec`](https://developer.apple.com/forums/thread/854443)
- Dev containers: [VS Code on bind-mount speed](https://code.visualstudio.com/remote/advancedcontainers/improve-performance),
  [Docker on WSL and file events](https://docs.docker.com/desktop/features/wsl/best-practices/)
