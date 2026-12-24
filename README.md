<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/icon/sb-lockup.svg">
    <source media="(prefers-color-scheme: light)" srcset="assets/icon/sb-lockup-light.svg">
    <img alt="Standard Beagle" src="assets/icon/sb-lockup-light.svg" width="440">
  </picture>
</p>

# BeagleTerm

A Windows desktop terminal whose sessions live on a server process, not in the window. Close the window and your shells, running commands, and agent chats are still there when you open it again. The same applies to WSL and SSH hosts, where BeagleTerm deploys its own session server for you.


## What you get

- **Persistent sessions.** A session server owns every terminal, agent chat, desktop layout, and command history. The window is a client that attaches and detaches. Closing a tab detaches it; the work keeps running and the tab returns from the **Closed here** list.
- **Remoting to WSL and SSH hosts.** `/wsl` and `/workspace user@host` open sessions served by a daemon on that machine. BeagleTerm uploads the daemon the first time and redeploys it when the app changes. Remote hosts must be Linux x64.
- **Dropping files and folders onto a host.** Drop them on a directory listing or the terminal, or use `/upload` and `/sync up`; bring a whole folder back with `/sync down` or a listing's **Download**. There is no mounted file share.
- **Automatic port forwarding for SSH workspaces.** The daemon notices a new listening TCP port, and the Ports drawer offers Forward, Always, Ignore, or Never.
- **Live output.** Commands that return objects render as interactive tables, git panels, and progress cards instead of text.
- **Cross-platform bash.** Each command line is tried as bash first (through PsBash) and falls back to PowerShell. `ls -la | Select-Object -First 5` keeps its rich table.
- **A dock for background work.** Long-running terminals show their activity state, status line, progress, and a live miniature of their screen. `bctl op start` runs a command that outlives the GUI. (`bctl` is BeagleTerm's command-line tool, pronounced *beagle control*, or *B control*; it was called `beaglectl` before.)
- **Coding agents.** `/claude` and `/acp` (`/acp copilot` for GitHub Copilot CLI, `/acp agy` for Antigravity, `/acp opencode`, `/acp codex`, `/acp cursor`, or any ACP agent) run as daemon-owned chats that survive a reload and show up in the dock when they need input.
- **Agents use the window, not just text.** An agent in a BeagleTerm terminal asks you questions as option cards, posts "done" and "needs you" to the Inbox and your phone, shows results as tables and charts, and opens dev servers in a browser panel. See [Agents in BeagleTerm](site/src/content/docs/guide/features/agents-in-beagleterm.md).

## Quick start

**Install.** One line, no admin rights, no prerequisites; run it again to upgrade.

Windows 11 x64, in PowerShell (or download [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/BeagleTerm-beta-win-Setup.exe) and run it):

```powershell
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
```

Linux x64 and macOS (macOS from the first release that carries its archive; the current beta has none):

```bash
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
```

The installer checks the download against the release's `SHA256SUMS`, installs for your user only, puts `bctl` on your `PATH`, and starts BeagleTerm. On Linux the window needs WebKitGTK 4.1 (`sudo apt install libwebkit2gtk-4.1-0`), and the installer tells you if it is missing.

**First run, in about a minute:**

1. Type `ls -la | Select-Object -First 5` in the first tab. A local session server is now running your shell.
2. Open another machine: `/wsl` (your default WSL distro) or `/workspace my-host` (any alias in `~/.ssh/config`). Or press **+** in the sidebar, then **Manage Connections... > Import SSH** or **Detect WSL** to list them all. BeagleTerm deploys its session server there for you.
3. Run `claude` (or `codex`, `gemini`, `opencode`) in that terminal. Close the window and reopen it: the agent is still running.
4. Let the agent drive BeagleTerm (questions as cards, notices, terminals): inside BeagleTerm, Claude Code loads the plugin on its own. For agents outside it, or other CLIs: `bctl agents setup --agent claude` (or `codex`, `opencode`, `gemini`, `copilot`, `all`).
5. Optional: answer your agents from your phone. **Settings > Remote access > Start the web host**, then **Pair a device** (needs Tailscale).

**Next:** [Your first session](site/src/content/docs/guide/first-session.md) · [Remoting](site/src/content/docs/guide/features/remoting.md) · [Coding agents](site/src/content/docs/guide/features/coding-agents.md) · [Phone access](site/src/content/docs/guide/features/phone-access.md) · [Install options](site/src/content/docs/guide/install.md)

## Status

- **Client platform:** Windows 11 x64 (installer, self-updating), Linux x64, and macOS on Apple silicon or Intel as an unsigned **preview**, not yet tested on a Mac. From the next release the Linux and macOS archives are self-contained (no .NET needed); they do not update themselves, so re-run the install line to upgrade, and the app tells you when there is a newer release. See [Install](site/src/content/docs/guide/install.md).
- **Remote hosts:** Linux x64 only.
- **Releases:** the current release is the beta [v1.2.0-beta.1](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.1) (no macOS archive; its Linux archive still needs the .NET 10 runtime, which `install.sh` installs into `~/.dotnet` for you); all releases are on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases). The asset links name the beta because GitHub's `releases/latest` skips prereleases; they move to `releases/latest/download/` at the first stable release.
- **bctl** on its own (v1.2.0-beta.1 still installs it under its old name, `beaglectl`): `curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.1/install-beaglectl.sh | BEAGLECTL_VERSION=v1.2.0-beta.1 sh`, or `go install github.com/standardbeagle/beagle-term/tools/bctl@latest`.
- **Updates and signing:** the Windows app updates itself from [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases) using a signed feed. Installers are not code-signed with Authenticode yet, so SmartScreen warns when a browser downloaded `Setup.exe` (the one-line installer downloads it without that prompt and checks its checksum).

## Build and run from source

Requirements: .NET 10 SDK, Node with pnpm, PowerShell 7, Go (`tman publish-win` builds `bctl` with it), and the `tman` task runner.

```powershell
tman gate                 # build and run the test suite
tman run --name backend  --replace --alias backend
tman run --name frontend --replace --alias frontend
tman publish-win          # produces publish/win-x64
```

See [CONTRIBUTING.md](CONTRIBUTING.md) for the development workflow and the [user guide](https://dev.standardbeagle.com/beagle-term/guide/) (source in [`site/src/content/docs/guide/`](site/src/content/docs/guide/)) for the full guide, including how BeagleTerm compares with other terminals, multiplexers, shells, and agent CLIs.

## Documentation site

`site/` is one Astro Starlight site, published to GitHub Pages at https://dev.standardbeagle.com/beagle-term/ by
`.github/workflows/deploy-docs.yml`:

- `/beagle-term/`: the landing page (`site/src/pages/index.astro`; its copy is in `site/src/data/landing.mjs`).
- `/beagle-term/guide/`: the user guide (`site/src/content/docs/guide/`).
- `/beagle-term/docs/`: the developer docs, rendered from the repository's `docs/` folder (`docs/design/` stays
  repo-only).

`cd site && npm install && npm run dev` serves it locally; `npm run build && npm run check:old-urls` builds it,
fails on a broken internal link, and proves every URL the earlier sites published still answers.

## Privacy

Usage statistics are off until you say yes. On first run
you are asked once, and shown the exact payload first. They are counts and ranges only, with no commands,
output, paths, host names or prompts. `DO_NOT_TRACK=1` or `BEAGLE_TELEMETRY=off` turns them off for good.
[docs/privacy/telemetry.md](docs/privacy/telemetry.md) lists every field, and the collector's source is in
[services/telemetry-collector](services/telemetry-collector).

## Security

Report vulnerabilities as described in [SECURITY.md](SECURITY.md).

## License

BeagleTerm is licensed under the [Apache License 2.0](LICENSE). The vendored terminal emulator in `third_party/XTerm.NET` is MIT-licensed and keeps its own [license](third_party/XTerm.NET/LICENSE). The patched `Photino.Native.dll` in `third_party/photino.Native` is Apache-2.0 and keeps its own [license](third_party/photino.Native/LICENSE); see [NOTICE](NOTICE).
