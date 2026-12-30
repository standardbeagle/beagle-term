// Old URLs that no longer name a page. GitHub Pages has no server-side redirects, so Astro emits each as a
// meta-refresh page carrying a canonical link to its destination. Keys and values are paths under the
// site's base (`/beagle-term`). scripts/check-old-urls.mjs proves every URL of the old sitemaps still
// answers; when the IA moves a page, add its old path here.
export const redirects = {
  // Docusaurus published guides/plugin-development.md under its frontmatter `id`.
  '/docs/guides/plugin-development-guide': '/docs/guides/plugin-development/',
  // The Docusaurus classic preset's blog route, empty but listed in its sitemap.
  '/blog': '/',
  // The comparison pages moved out of the user guide to a top-level /compare/ (IA plan §6.1, P0).
  '/guide/compare/overview': '/compare/',
  '/guide/compare/terminals': '/compare/terminals/',
  '/guide/compare/multiplexers': '/compare/multiplexers/',
  '/guide/compare/shells': '/compare/shells/',
  '/guide/compare/agent-clis': '/compare/agent-clis/',
  // The command-line tool was renamed from beaglectl to bctl.
  '/guide/reference/beaglectl': '/guide/reference/bctl/',
  // The first draft of the session stories described classes and messages that are gone.
  '/docs/stories/session-user-stories': '/docs/stories/production-user-journeys/',
  // The terminal socket is gone; what stays, the control socket, is described in the API overview.
  '/docs/features/terminal-socket-protocol': '/docs/api/overview/',
};

// A redirect from a page to itself replaces that page with an endless refresh, and the build stays green.
for (const [from, to] of Object.entries(redirects)) {
  if (from.replace(/\/$/, '') === to.replace(/\/$/, '')) throw new Error(`redirects.mjs: ${from} redirects to itself`);
}
