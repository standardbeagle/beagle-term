// The landing page's words, kept apart from its layout (src/pages/index.astro) so the copy can be rewritten
// without touching structure or SEO plumbing. PLACEHOLDER COPY: drawn from README.md and the guide, to be
// replaced by the docs content pass. Every feature must stay a real, shipped one, linked to its guide page.
// `href` values are paths under the site's base and are resolved by the page.

export const landing = {
  // <title> and meta description: unique to this page.
  title: 'BeagleTerm: a desktop terminal whose sessions outlive the window',
  // At most ~155 characters, so search results show all of it.
  description:
    'BeagleTerm is an open-source desktop terminal that keeps shells, builds and coding-agent chats running on a session server, locally, in WSL or over SSH.',
  // Describes the social card itself (public/og/beagle-term.png).
  ogImageAlt: 'BeagleTerm by Standard Beagle: terminal sessions that outlive the window. Windows, WSL, SSH, agent chats.',

  hero: {
    eyebrow: 'BeagleTerm · open-source desktop terminal',
    heading: 'Close the window. Your work keeps running.',
    pitch:
      'BeagleTerm runs every shell, build and agent chat on a session server, not in the window. Reopen it and everything is where you left it, on this machine, in WSL, or on an SSH host.',
    primary: { label: 'Install BeagleTerm', href: '/guide/install/' },
    secondary: { label: 'Read the guide', href: '/guide/' },
    platforms: 'Windows 11 x64 · Linux x64 · macOS preview · Apache-2.0',
    // One line on how it differs, with the comparison as its proof.
    differs: 'Like tmux, but for the whole window: tabs, layout, rich output and agent chats persist, and BeagleTerm installs its session server on WSL and SSH hosts for you.',
    compare: { label: 'How it compares', href: '/guide/compare/overview/' },
  },

  demo: {
    heading: 'See BeagleTerm at work',
    caption: 'An illustration: the dock shows a build still running while an agent waits for your answer. A recorded walkthrough is on its way; until then, [the user guide](/guide/) shows each feature step by step.',
    // Set `src` (an .mp4/.webm under public/, or a URL) when the demo-video harness publishes one.
    src: undefined,
    title: 'BeagleTerm demo: sessions that survive closing the window',
  },

  features: {
    heading: 'BeagleTerm features',
    items: [
      {
        title: 'Persistent sessions',
        body: 'A session server owns every terminal, agent chat, desktop layout and command history. Closing a tab detaches it; the work keeps running.',
        href: '/guide/features/persistence/',
      },
      {
        title: 'A dock for background work',
        body: 'Long-running terminals show their activity state, progress and a live miniature of their screen, and flag you when they need input.',
        href: '/guide/features/background-and-dock/',
      },
      {
        title: 'Built-in coding agents',
        body: '`/claude`, `/pilot` (GitHub Copilot) and `/acp` agents run as chats the session server owns, so they survive a reload.',
        href: '/guide/features/coding-agents/',
      },
      {
        title: 'WSL and SSH remoting',
        body: '`/wsl` and `/workspace user@host` open sessions served by a daemon on that machine. BeagleTerm deploys it for you and redeploys it when the app changes.',
        href: '/guide/features/remoting/',
      },
      {
        title: 'Drop files onto a host',
        body: 'Drop files and folders on a directory listing or the terminal, and they go to the host over the connection it already has.',
        href: '/guide/features/file-transfer/',
      },
      {
        title: 'Automatic port forwarding',
        body: 'On an SSH workspace, a new listening port is noticed and offered for forwarding: Forward, Always, Ignore or Never.',
        href: '/guide/features/port-forwarding/',
      },
      {
        title: 'Live output',
        body: 'Commands that return objects render as interactive tables, git panels and progress cards instead of text.',
        href: '/guide/features/live-output/',
      },
      {
        title: 'Bash and PowerShell, one prompt',
        body: 'Type bash or PowerShell on Windows, WSL or an SSH host. A mixed pipeline such as `ls -la | Select-Object -First 5` still renders as a table.',
        href: '/guide/features/bash/',
      },
      {
        title: 'Agents use the window',
        body: 'An agent asks you questions as option cards, posts "needs you" to the Inbox and your phone, and shows results as tables and charts.',
        href: '/guide/features/agents-in-beagleterm/',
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
