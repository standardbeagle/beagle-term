// The landing page's words, kept apart from its layout (src/pages/index.astro) so the copy can be rewritten
// without touching structure or SEO plumbing. PLACEHOLDER COPY: drawn from README.md and the guide, to be
// replaced by the docs content pass. Every feature must stay a real, shipped one, linked to its guide page.
// `href` values are paths under the site's base and are resolved by the page.

export const landing = {
  // <title> and meta description: unique to this page.
  title: 'Persistent terminal for AI agents and shells | BeagleTerm',
  // At most ~160 characters, so search results show all of it.
  description:
    'A terminal for AI agents: close the window and your shells, builds and coding agents keep running on Windows, in WSL and over SSH. One Inbox for what needs you.',
  // Describes the social card itself (public/og/beagle-term.png).
  ogImageAlt: 'BeagleTerm by Standard Beagle: terminal sessions that outlive the window. Windows, WSL, SSH, agent chats.',

  hero: {
    eyebrow: 'BeagleTerm · open-source terminal for AI agents',
    heading: 'The terminal where your shells and coding agents keep running after you close it.',
    pitch:
      'A session server on each machine (your PC, a WSL distro or a Linux x64 SSH host) keeps every shell, build and coding agent running there. When an agent is waiting on you, it shows up in one Inbox on your desktop or, with the optional web host, on your phone.',
    primary: { label: 'Install BeagleTerm', href: '/guide/install/' },
    secondary: { label: 'Read the guide', href: '/guide/' },
    platforms: 'Windows 11 x64 · Linux x64 · macOS preview · Apache-2.0',
    // One line on how it differs, with the comparison as its proof.
    differs: 'Like tmux, but for the whole window: tabs, layout, rich output and agent chats persist, and BeagleTerm installs its session server on WSL and SSH hosts for you.',
    compare: { label: 'How it compares', href: '/compare/' },
  },

  demo: {
    heading: 'See BeagleTerm at work',
    caption: 'An illustration: the dock shows a build still running while an agent waits for your answer. A recorded walkthrough is on its way; until then, [the user guide](/guide/) shows each feature step by step.',
    // Set `src` (an .mp4/.webm under public/, or a URL) when the demo-video harness publishes one.
    src: undefined,
    title: 'BeagleTerm demo: shells, builds and coding agents surviving a closed window',
  },

  features: {
    heading: 'A terminal for AI agents, where work outlives the window',
    items: [
      {
        title: 'Persistent sessions',
        body: 'A session server owns every terminal, agent chat, desktop layout and command history. Closing a tab detaches it; reattaching paints the current screen, including htop, vim and any Sixel image still showing. A session-server restart or host reboot ends running processes.',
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
        body: 'Start Claude Code with `/claude`, GitHub Copilot with `/pilot`, or an ACP agent such as Gemini CLI or opencode with `/acp`. Codex and other agent CLIs run at a shell prompt, and their state is tracked. BeagleTerm has no model of its own; bring your CLI and account.',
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
    heading: 'Install, docs and source',
    links: [
      { title: 'Install BeagleTerm', body: 'Choose the installer or archive for your platform.', href: '/guide/install/', primary: true },
      { title: 'User guide', body: 'Install, your first session, every feature, and how BeagleTerm compares.', href: '/guide/' },
      { title: 'Developer docs', body: 'Architecture, protocols, the plugin and message APIs, and the session server.', href: '/docs/' },
      { title: 'Source on GitHub', body: 'Code, issues and contributing.', href: 'repo' },
      { title: 'Releases', body: 'Every release with its notes and downloads.', href: 'releases' },
    ],
  },
};
