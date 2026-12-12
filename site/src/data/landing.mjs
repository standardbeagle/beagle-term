// The landing page's words, kept apart from its layout (src/pages/index.astro) so the copy can be rewritten
// without touching structure or SEO plumbing. Every feature is a real, shipped one, linked to its guide page.
// `href` values are paths under the site's base and are resolved by the page ('repo' and 'releases' resolve
// to the GitHub URLs in src/brand/brand.mjs).

export const landing = {
  // <title> and meta description: unique to this page.
  title: 'Terminal for AI agents that keeps running | BeagleTerm',
  description:
    'A terminal for AI agents: close the window and your shells, builds and coding agents keep running on Windows, in WSL and over SSH. One Inbox for what needs you.',

  hero: {
    eyebrow: 'Open-source desktop terminal',
    heading: 'The terminal where your shells and coding agents keep running after you close it.',
    pitch:
      'A session server owns every shell, build and coding agent locally, in WSL and over SSH. When an agent needs a decision, it asks you in one Inbox on your desktop or on your phone.',
    primary: { label: 'Download the beta', href: '/download/' },
    secondary: { label: 'How it compares', href: '/compare/' },
    platforms: 'Windows 11 x64 · Linux x64 · macOS preview · Apache-2.0',
  },

  demo: {
    heading: 'See it survive a closed window',
    caption:
      'Demo clips are on the way: a build surviving a closed window, an agent asking in the Inbox, and opening an SSH host in one command. Demo agents are scripted stand-ins.',
    // Set `src` (an .mp4/.webm under public/, or a URL) when the demo-video harness publishes one.
    src: undefined,
    title: 'BeagleTerm demo: shells, builds and coding agents surviving a closed window',
  },

  features: {
    heading: 'A terminal for AI agents that outlives its window',
    items: [
      {
        title: 'Persistent sessions',
        body: 'A session server owns every terminal, agent chat, desktop layout and command history. Closing a tab detaches it; reattaching paints the current screen, including htop, vim and Sixel images still on screen.',
        href: '/guide/features/persistence/',
      },
      {
        title: 'Agents ask, you answer',
        body: 'With the bundled agent plugin and `beaglectl mcp`, coding agents ask for decisions as option cards in one Inbox and show tables, plans or diffs beside their terminal.',
        href: '/guide/features/agents-in-beagleterm/',
      },
      {
        title: 'Answer from your phone',
        body: 'The optional `beagle-web` host shows the same Inbox on your phone over your Tailscale tailnet. Pair with a one-time QR code, set per-device permissions, and revoke a device immediately.',
        href: '/guide/features/phone-access/',
      },
      {
        title: 'WSL and SSH hosts, deployed for you',
        body: '`/wsl` and `/workspace user@host` deploy the session server to a Linux x64 host on first connect and redeploy when the app changes. If the host has no .NET 10 runtime, BeagleTerm uploads a self-contained payload, so you install nothing there.',
        href: '/guide/features/remoting/',
      },
      {
        title: 'Coding agents you bring',
        body: 'Run `/claude`, `/pilot` (GitHub Copilot) or `/acp` agents as server-owned chats, or start any agent CLI at a shell prompt. BeagleTerm has no model of its own; bring your CLI and account.',
        href: '/guide/features/coding-agents/',
      },
      {
        title: 'A dock for background work',
        body: 'Backgrounded terminals show their activity state, progress and a live miniature, and raise attention when an agent needs input. `beaglectl op start` runs jobs with the window closed.',
        href: '/guide/features/background-and-dock/',
      },
      {
        title: 'Automatic port forwarding',
        body: 'On an SSH workspace, the session server detects new listening TCP ports and offers each one in the Ports drawer: Forward, Always, Ignore or Never.',
        href: '/guide/features/port-forwarding/',
      },
      {
        title: 'Drop files onto a host',
        body: 'Drop files or folders on a directory listing or the terminal to upload over the connection it already holds, or use `/upload` and `/sync up`. There is no mounted file share.',
        href: '/guide/features/file-transfer/',
      },
      {
        title: 'PowerShell objects as grids',
        body: 'Commands that return objects render as grids you can sort, filter and group inline, with selected rows bound to `$sel`. Each line is tried as bash first through PsBash, then PowerShell.',
        href: '/guide/features/live-output/',
      },
    ],
  },

  more: {
    heading: 'Status, comparisons and docs',
    links: [
      {
        title: 'Limitations and status',
        body: 'Beta on Windows 11 x64 and Linux x64. macOS is an untested preview, remote hosts must be Linux x64, and the Windows installer is not Authenticode-signed yet.',
        href: '/guide/reference/limitations/',
      },
      {
        title: 'Choose something else if…',
        body: 'Compare BeagleTerm with tmux, Zellij, Warp, Windows Terminal and agent CLIs, and see where another tool fits better.',
        href: '/compare/',
      },
      {
        title: 'User guide',
        body: 'Install steps, your first session, remoting, coding agents and reference pages.',
        href: '/guide/',
      },
      {
        title: 'Developer docs',
        body: 'Session server architecture, protocols, the plugin and message APIs, and building from source.',
        href: '/docs/',
      },
    ],
  },
};
