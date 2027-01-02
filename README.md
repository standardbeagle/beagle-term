<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/icon/sb-lockup.svg">
    <source media="(prefers-color-scheme: light)" srcset="assets/icon/sb-lockup-light.svg">
    <img alt="Standard Beagle" src="assets/icon/sb-lockup-light.svg" width="440">
  </picture>
</p>

# BeagleTerm

BeagleTerm is a desktop terminal for Windows and Linux (with a macOS preview) whose sessions run in a background session server, not in the window. Close a tab or the window and your shells, commands, and coding agents keep running, locally or on WSL and SSH hosts. Rebooting the machine the session server runs on, or stopping that server, ends them.

[![Play the film: BeagleTerm window with npm run build counting in its own terminal above a file table and a free command bar below](https://raw.githubusercontent.com/standardbeagle/beagle-term-media/629240db5bd35ed2d7600c154a5d934964a0691e/more-than-one-prompt/more-than-one-prompt-poster.webp)](https://dev.standardbeagle.com/beagle-term/#demo-heading)

[Watch the 1:17 film with sound and captions](https://dev.standardbeagle.com/beagle-term/#demo-heading): `npm run build` keeps counting without taking your prompt while you sort a file table, answer a scripted coding assistant, and reload the window.

## Quick start

### Install

One command installs BeagleTerm for your user without admin rights, checks `SHA256SUMS`, adds BeagleTerm's `bctl` CLI to `PATH`, and opens it. Run it again to upgrade.

Windows 11 x64 packages include the .NET runtime, so no .NET has to be installed first. The one-line installer and `Setup.exe` do not download .NET or ask for administrator approval for it. Run this in PowerShell, or download [`BeagleTerm-beta-win-Setup.exe`](https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/BeagleTerm-beta-win-Setup.exe) (unsigned; Windows shows a SmartScreen warning when you start it):

```powershell
irm https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.ps1 | iex
```

Linux x64 needs WebKitGTK 4.1 and libnotify (`sudo apt install libwebkit2gtk-4.1-0 libnotify4` on Debian/Ubuntu); the installer names both if either is missing. The same line installs the unsigned, unnotarized macOS preview on Apple silicon or Intel:

```bash
curl -fsSL https://raw.githubusercontent.com/standardbeagle/beagle-term/main/scripts/install.sh | sh
```

### Try it locally

Each sidebar tab is a **desktop** owned by your session server. Its **console** is where you type at the command bar, and built-ins like `sleep` and `ls` run there. A program that draws its own screen, such as `vim` or `htop`, or anything started with `/x`, runs in a **terminal** of its own.

1. **Outlive a window close.** Run `sleep 600` in the command bar; it reads `Running...`. Close and reopen BeagleTerm: it's still running and the bar still reads `Running...`. Press `Ctrl+C` to cancel it.
2. **Detach and reattach.** Click the command bar, press `Ctrl+W`, and confirm the detach prompt. The desktop leaves the tabs (if it was your last, a fresh one opens), its work keeps running, and it appears under **Closed here** in the sidebar. Click `⟳` to reattach it, or `⏻` to shut it down and end its work. Inside a focused terminal, `Ctrl+W` goes to that program instead.
3. **Mix bash and PowerShell.** Run `ls -la | Select-Object -First 5`: `ls -la` is bash, `Select-Object` is PowerShell, and the result is a file table you can sort by name, size, or modified time.

### Try next (optional)

- **WSL or SSH:** To run this desktop's console on a Linux x64 host, run `/wsl` or `/workspace my-host` (a `~/.ssh/config` alias), or use **+** > **Manage Connections...** to import SSH or detect WSL.
- **Coding agents:** Run `claude`, `codex`, `gemini`, or `opencode`, then close and reopen the window to return to it.
- **Phone access:** To reach desktops over Tailscale, open **Settings > Remote access > Start the web host**, then click **Pair a device** and approve it.

**Next:** [Your first session](site/src/content/docs/guide/first-session.md) · [Remoting](site/src/content/docs/guide/features/remoting.md) · [Coding agents](site/src/content/docs/guide/features/coding-agents.md) · [Phone access](site/src/content/docs/guide/features/phone-access.md) · [Install options](site/src/content/docs/guide/install.md)

## What you get

- **Persistent sessions.** The session server owns your desktops, terminals, chats, and command history, repainting live screens (`vim`, `htop`) with 500 lines of scrollback by default. Live session-server upgrades on Linux and Windows (not macOS yet) hand terminals to the new server and ask before ending console commands or Agent Client Protocol (`/acp`) chats. On Windows, in-app updates normally keep programs in local terminals running, starting with v1.2.0-beta.4, and ask first if the session server runs from the install folder. Updating from an older release with its in-app button stops the local session server and ends local programs, so finish them first.
- **Remoting to WSL and SSH hosts.** With `/wsl` or `/workspace user@host` on a Linux x64 host, BeagleTerm installs and updates a session server there so remote work survives a dropped connection. Elsewhere, `/ssh` runs an SSH client in your session server, so remote work doesn't survive a dropped connection. PowerShell Remoting tabs work once `Enable-PSRemoting` is on, and BeagleTerm installs nothing there.
- **File and folder transfers.** Send files without a mounted share by dropping files or folders onto a listing or terminal, or with `/upload` and `/sync up`. Pull them back with `/sync down` or **Download** on a listing.
- **Automatic port forwarding.** When an SSH workspace listens on a TCP port, the Ports drawer offers **Forward**, **Always**, **Ignore**, or **Never**. Because the window holds the forwards, they stop when it closes. When BeagleTerm reopens and detects the port again, it restores ports marked **Always** and any forward you hadn't stopped.
- **Grids and status views.** Piping bash into PowerShell keeps objects, so `ps aux | Select-Object -First 5` draws a grid with **Filter**, **Group**, and selected rows in `$sel`. In a repo, `git status` opens a status view unless you pass flags or press `Ctrl+Enter`.
- **A dock for background work.** To watch a terminal without leaving it open, press `Ctrl+Shift+D` or click **Dock** on its header to park it in the right-hand dock as a live card; a failed run stays near the top until you've seen it. A program in its own terminal leaves the command bar free for the next command, and only such a program can go to the dock (start a build script as `/x ./build.sh`); for commands that shouldn't need the window, use `bctl op start`.
- **Coding agents as persistent chats.** Run `/claude` for Claude, or `/acp` for ACP agents (`/acp copilot`, `/acp agy`, `/acp opencode`, `/acp codex` with `codex-acp`, `/acp cursor`, or any ACP CLI). Your session server owns them, so they survive reloads and show `needs-input` on their dock card when waiting on you.
- **Agents that use the window.** With BeagleTerm's own plugin for coding agents on, they ask questions as option cards, draw tables and charts, open dev servers in a browser panel, and post "done" and "needs you" to the **Inbox (beta)** and, with Remote access on, your phone. Claude Code loads the plugin on its own from version 2.1.280 inside BeagleTerm; for other CLIs or outside terminals, run `bctl agents setup --agent codex` (or `opencode`, `gemini`, `copilot`, `claude`, `all`). See [Agents in BeagleTerm](site/src/content/docs/guide/features/agents-in-beagleterm.md).
- **Mosh.** To survive sleep, network changes, and packet loss, `mosh://user@host` uses SSH, `mosh-server` 1.4, and UDP ports 60000-61000. Your session server keeps these terminals across window closes, though they block server replacement until closed; see [Terminals over Mosh](docs/features/mosh.md).

## Status

- **Releases:** The current beta is [v1.2.0-beta.4](https://github.com/standardbeagle/beagle-term-releases/releases/tag/v1.2.0-beta.4); all builds are on the [releases page](https://github.com/standardbeagle/beagle-term-releases/releases).
- **Updates and signing:** Windows updates check a signed feed in [standardbeagle/beagle-term-releases](https://github.com/standardbeagle/beagle-term-releases) (see Persistent sessions for how v1.2.0-beta.4 handles local sessions), though the installer isn't Authenticode-signed yet. Self-contained Linux and macOS archives (no .NET needed) flag updates without self-updating; re-run the install line to upgrade, or see [Install](site/src/content/docs/guide/install.md).
- **Standalone `bctl`:** Install with `curl -fsSL https://github.com/standardbeagle/beagle-term-releases/releases/download/v1.2.0-beta.4/install-bctl.sh | sh`, or build `main` with `go install github.com/standardbeagle/beagle-term/tools/bctl@latest`.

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

Packaged builds of v1.2.0-beta.4 have no usage statistics. The app does not ask about them, and it does not collect, store, or send any usage data. The code for opt-in statistics is in this repository but switched off in packaged builds; [docs/privacy/telemetry.md](docs/privacy/telemetry.md) describes it, and [services/telemetry-collector](services/telemetry-collector) holds the collector source.

## Security

Report vulnerabilities as described in [SECURITY.md](SECURITY.md).

## License

BeagleTerm is licensed under the [Apache License 2.0](LICENSE). The vendored terminal emulator in `third_party/XTerm.NET` is MIT-licensed and keeps its own [license](third_party/XTerm.NET/LICENSE). The patched `Photino.Native.dll` in `third_party/photino.Native` is Apache-2.0 and keeps its own [license](third_party/photino.Native/LICENSE); see [NOTICE](NOTICE).
