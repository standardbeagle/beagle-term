// The landing page's words, kept apart from its layout (src/pages/index.astro) so the copy can be rewritten
// without touching structure or SEO plumbing. The voice rule in docs/content/docs-voice.md owns these words.
// Every feature must stay a real, shipped one, linked to its guide page.
// `href` values are paths under the site's base and are resolved by the page.

export const landing = {
  // <title> and meta description: unique to this page.
  title: 'Persistent terminal for AI agents and shells | BeagleTerm',
  // At most ~160 characters, so search results show all of it.
  description:
    "Close BeagleTerm and your shells, builds, and coding agents keep running on Windows, Linux, WSL, and SSH. Reopen it and your terminals and chats come back.",
  // Describes the social card itself (public/og/beagle-term.png).
  ogImageAlt: 'BeagleTerm by Standard Beagle: terminal sessions that outlive the window. Windows, WSL, SSH, agent chats.',

  hero: {
    eyebrow: 'BeagleTerm · open source · persistent terminal',
    heading: 'Close the window and your shells, builds, and coding agents keep running.',
    pitch:
      "A session server runs your programs on your computer, in WSL, or on a Linux x64 SSH host. The window just displays them, so reopening puts you right back in your terminals and chats.",
    primary: { label: 'Install BeagleTerm', href: '/guide/install/' },
    secondary: { label: 'Read the guide', href: '/guide/' },
    platforms: 'Beta · Windows 11 x64 · Linux x64 · macOS preview (unsigned) · Apache-2.0',
    // One line on how it differs, with the comparison as its proof.
    differs:
      'Instead of one prompt in one window, each sidebar tab is a desktop where you type commands like ls in its console and programs like htop or make build get their own terminals beside your chats.',
    compare: { label: 'How it compares', href: '/compare/' },
  },

  demo: {
    heading: "More than one prompt in one window",
    caption:
      "Watch `npm run build` leave your prompt free for a file table, move to the dock, and survive a reload beside a scripted coding assistant. If you can't play the video, [the user guide](/guide/) covers each feature.",
    // Set `src` (an .mp4/.webm under public/, or a URL) when the demo-video harness publishes one.
    src: undefined,
    title: "BeagleTerm walkthrough: more than one prompt in one window",
  },

  features: {
    heading: 'What you get in BeagleTerm',
    items: [
      {
        title: 'Desktops you can close and reattach',
        body: "Close a desktop and BeagleTerm asks first if something is running; its work goes on under \"Closed here\" in the sidebar, where the reattach icon on its row brings it back. Shutting it down, rebooting, or stopping the session server ends its processes. On Windows and Linux only, a session-server upgrade keeps open terminals running and asks before ending anything it can't carry over; an update inside the Windows app in the current beta stops the local session server, and asks first.",
        href: '/guide/features/persistence/',
      },
      {
        title: 'Run programs side by side, or dock them',
        body: "A program on PATH like `make build` or `htop`, or anything started with `/x`, gets its own terminal, and the command bar stays free while it runs. Click the command bar to run another command below it. To put it aside with a live miniature, dock it (Dock in its header, or Ctrl+Shift+D). A failed run stays near the top of the dock until you've seen it. For jobs without the window, run `bctl op start` (`bctl` is BeagleTerm's CLI).",
        href: '/guide/features/background-and-dock/',
      },
      {
        title: 'Structured output as interactive grids',
        body: 'The console tries bash first, then PowerShell, so you can mix both. Run `ps aux | Select-Object -First 5` to pipe bash into PowerShell and get five processes in a grid you can sort, filter, and group; the rows you tick can be used in your next command as `$sel`.',
        href: '/guide/features/live-output/',
      },
      {
        title: 'WSL and SSH hosts, set up for you',
        body: "Type `/wsl` or `/workspace user@host` in the console and BeagleTerm uploads and updates a session server there, so work survives a dropped connection. Remote session servers need Linux x64. Other hosts work in a plain `/ssh` terminal or PowerShell Remoting tab (when enabled there), without a session server. A plain `/ssh` terminal keeps running when you close the window, but ends when the connection drops.",
        href: '/guide/features/remoting/',
      },
      {
        title: 'Bring your own coding agents',
        body: "Use the coding agent you already have. Type `/claude` for Claude Code, `/acp` for an Agent Client Protocol tool (GitHub Copilot CLI, Antigravity, opencode, Codex via `codex-acp`, Cursor, or any ACP CLI), or run a coding agent's CLI in a terminal.",
        href: '/guide/features/coding-agents/',
      },
      {
        title: 'Remote ports offered as they open',
        body: 'When a program listens on a TCP port on an SSH host opened with `/workspace`, BeagleTerm offers to forward it in the status bar. The window holds forwards, so they stop when it closes. Ports you had not stopped, or marked Always, are forwarded again once BeagleTerm reopens and detects them.',
        href: '/guide/features/port-forwarding/',
      },
      {
        title: 'Drop and sync files with remote hosts',
        body: "There's no mounted file share, so you move files explicitly. Drop files or folders onto a remote directory listing or terminal to upload, use `/upload` or `/sync up` to send up, and `/sync down` or Download on a listing to pull back.",
        href: '/guide/features/file-transfer/',
      },
      {
        title: 'Answer coding agents in the Inbox (beta)',
        body: "With BeagleTerm's bundled plugin, coding agents send questions to one Inbox instead of hiding them in a tab. Claude Code 2.1.280+ loads it automatically in BeagleTerm terminals (turn it off in Settings > Add-ons). For Codex, opencode, Gemini, or Copilot, run `bctl agents setup --agent codex` once, naming your agent after `--agent`.",
        href: '/guide/features/agents-in-beagleterm/',
      },
      {
        title: 'Check the Inbox (beta) from your phone',
        body: 'To check the Inbox away from your desk, open Settings > Remote access, click "Start the web host", and pair with a one-time QR code (good for five minutes). Both devices need Tailscale, and your computer asks before letting the phone in.',
        href: '/guide/features/phone-access/',
      },
    ],
  },

  more: {
    heading: 'Install, docs, and source',
    links: [
      { title: 'Install BeagleTerm', body: 'Pick the installer or archive for Windows 11 x64, Linux x64, or the unsigned macOS preview. Installers add bctl to PATH; Linux needs WebKitGTK 4.1 and libnotify.', href: '/guide/install/', primary: true },
      { title: 'User guide', body: 'Walk through setup, your first session, each feature, and how BeagleTerm compares.', href: '/guide/' },
      { title: 'Developer docs', body: 'Read how the architecture, protocols, session server, and plugin and message APIs fit together.', href: '/docs/' },
      { title: 'Source on GitHub', body: 'Explore the code, open an issue, or contribute a change.', href: 'repo' },
      { title: 'Releases', body: 'See every release with its notes, downloads, and SHA256SUMS.', href: 'releases' },
    ],
  },
};
