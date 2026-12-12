// Old URLs that no longer name a page. GitHub Pages has no server-side redirects, so Astro emits each as a
// meta-refresh page carrying a canonical link to its destination. Keys and values are paths under the
// site's base (`/beagle-term`). scripts/check-old-urls.mjs proves every URL of the old sitemaps still
// answers; when the IA moves a page, add its old path here.
export const redirects = {
  // Docusaurus published guides/plugin-development.md under its frontmatter `id`.
  '/docs/guides/plugin-development-guide': '/docs/guides/plugin-development/',
  // The Docusaurus classic preset's blog route, empty but listed in its sitemap.
  '/blog': '/',
};
