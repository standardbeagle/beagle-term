---
title: BeagleTerm vs Warp
description: "BeagleTerm is an Apache-2.0, open-source Warp alternative with no account of its own. Compare license, hosts, persistence and agents, and where Warp is better."
head:
  - tag: title
    content: "BeagleTerm vs Warp: an open-source Warp alternative"
---

BeagleTerm is an open-source Warp alternative that keeps shells and coding agents running on your own machines after you close the window. It is Apache-2.0 and needs no BeagleTerm account. Warp's client is also open source, under AGPL-3.0, and Warp offers cloud agent orchestration through Oz.

:::note[Choose Warp instead if...]
- You want a terminal that ships weekly; BeagleTerm is still in beta (Warp's cadence checked `2026-12-12`).
- You want Warp's Oz to run agents in the cloud, or want to use your own model API key (BYOK) on Warp's free plan (checked `2026-12-12`).
- You connect to macOS remote hosts: SSH Warpify installs a companion on Linux and macOS hosts (checked `2026-11-06`), while BeagleTerm remote hosts must be Linux x64.

:::

**Two BeagleTerm limits to weigh** (check Warp's download and install pages for its side):

- **A Mac as your daily desktop:** BeagleTerm on macOS is an untested preview with no archive in the current beta.
- **A signed Windows installer or a winget package:** BeagleTerm offers neither yet. <!-- VERIFY: Warp installer signing and package-manager distribution; not stated in the compare sources (BeagleTerm's side is sourced: no Authenticode signature, not on winget) -->

**Last verified** (Warp ships weekly, so this page is re-checked monthly):

- **Checked `2026-11-06`**, from Warp's documentation: license, SSH Warpify, account status.
- **Checked `2026-12-12`**, from Warp's blog and changelog: Oz launch (2026-02-10), Claude Code and Codex orchestration (2026-03-31), open-source ADE announcement (2026-04-28), BYOK on the free plan (2026-05-20).

In the table, a date in code format is the day a fact was checked; a plain date is when Warp shipped or announced something. <!-- NEEDS SOURCE: current Warp version and upstream URLs for Warp's AGPL-3.0 license/open-source ADE announcement (2026-04-28), Oz launch (2026-02-10), Claude Code and Codex orchestration (2026-03-31), BYOK on the free plan (2026-05-20), SSH Warpify docs, current account requirement, desktop OS matrix, and session persistence across window close -->

## Side-by-side comparison

Where the sources checked did not document a Warp feature, the cell says "Not documented in the sources checked", which does not mean Warp lacks it.

| Area | BeagleTerm | Warp |
| --- | --- | --- |
| License | Apache-2.0 (vendored `XTerm.NET` is MIT; patched `Photino.Native.dll` is Apache-2.0) | Client is AGPL-3.0 with MIT UI crates (`2026-11-06`). Open-source ADE announced 2026-04-28 (`2026-12-12`) |
| Account and cloud service | No BeagleTerm account and no cloud service; you bring your own agent CLI accounts | Whether an account is required was not clear from the sources checked (`2026-11-06`). BYOK on the free plan since 2026-05-20 (`2026-12-12`) <!-- NEEDS SOURCE: current Warp account requirement --> |
| Desktop client platforms | Windows 11 x64 (self-updating installer, portable zip); Linux x64 (archive, needs .NET 10 runtime and WebKitGTK 4.1, no self-update); macOS is an untested preview with no archive in the current beta | Not documented in the sources checked <!-- NEEDS SOURCE: Warp supported desktop OS list --> |
| Persistence across window close | A built-in session server keeps terminals and agent chats running when the window closes or is killed, locally and in `/wsl` and `/workspace` sessions; raw `/ssh` and `/docker` tabs do not persist. On Linux, a live server upgrade keeps terminals running; a Windows app update restarts the local server and stops local processes (transcripts stay) | Not documented in the sources checked <!-- NEEDS SOURCE: Warp session persistence behaviour on window close --> |
| Remote host setup | `/wsl` and `/workspace user@host` deploy the session server automatically; you do not install .NET yourself. Linux x64 hosts only; no ARM64 or macOS hosts | SSH Warpify installs a companion on Linux and macOS hosts (`2026-11-06`) |
| Coding agents | Runs the agent CLIs you bring, with no built-in model, locally, in WSL, or over SSH: `/claude`, `/pilot`, `/acp`, and 13 CLIs detected at a prompt. One Inbox collects approval prompts from Claude Code, Codex CLI, and Gemini CLI. Includes `beaglectl mcp` and an agent plugin with 15 skills. Phone access is optional, over your Tailscale tailnet (`beagle-web`) | Oz orchestrates cloud agents (launched 2026-02-10), including Claude Code and Codex (since 2026-03-31). Open-source ADE announced 2026-04-28; BYOK on the free plan since 2026-05-20. All checked `2026-12-12` |
| Ports and file transfer | SSH workspaces detect listening TCP ports and offer to forward them (forwarding stops when the window closes); drag-and-drop upload (`/upload` capped at 50 MiB, no SFTP browser, no directory download, no mounted share) | Not documented in the sources checked <!-- NEEDS SOURCE: Warp file transfer and SSH port forwarding --> |
| Release maturity and signing | Beta; Windows installer is not Authenticode-signed yet (SmartScreen warns; update feed is signed); not yet on winget | Weekly releases (`2026-12-12`). Installer signing and package managers not documented in the sources checked |

## Where your agents run

In BeagleTerm, the session server and your agent CLIs run on your computer, in WSL, or on a Linux x64 SSH host. Your agent provider still handles model access. Optional phone access uses your own Tailscale tailnet.

Choose Warp if you want weekly releases, cloud agent orchestration through Oz, or an SSH companion for macOS hosts. Choose BeagleTerm if you want an Apache-2.0 client with no vendor account, and a session server on your own machine or Linux x64 host that keeps shells and agents running after you close the window. The Warp sources checked do not say whether closing Warp's window keeps a local process running, so check Warp's current session documentation if that decides it for you.

## Related pages

- [How BeagleTerm compares](../): overview of all comparisons.
- [Other terminals](../terminals/): Windows Terminal, WezTerm, Ghostty, kitty, Alacritty, Wave Terminal, Tabby, iTerm2, Hyper, and Rex.
- [Session persistence](../../guide/features/persistence/): how BeagleTerm's session server keeps shells and agents running.
- [Coding agents in BeagleTerm](../../guide/features/coding-agents/): `/claude`, `/pilot`, `/acp`, hooks, and the `beagleterm` agent plugin.
- [BeagleTerm limitations](../../guide/reference/limitations/): full list of current limits.
- [Install BeagleTerm](../../guide/install/): Windows installer, portable zip, and Linux archive.

If a Warp feature or date on this page has changed, use **Edit this page** below. <!-- NEEDS SOURCE: comparison-correction GitHub issue template URL -->
