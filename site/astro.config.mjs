// @ts-check
import { fileURLToPath } from 'node:url';
import { copyFile, access } from 'node:fs/promises';
import { defineConfig } from 'astro/config';
import { unified } from '@astrojs/markdown-remark';
import starlight from '@astrojs/starlight';
import starlightLinksValidator from 'starlight-links-validator';
import remarkRepoDocs from './plugins/remark-repo-docs.mjs';
import remarkFilms from './plugins/remark-films.mjs';
import brandAssets from './plugins/brand-assets.mjs';
import publishedFilms from './plugins/published-films.mjs';
import { redirects } from './redirects.mjs';
import { brand } from './src/brand/brand.mjs';

// One site for all of https://dev.standardbeagle.com/beagle-term/:
//   /beagle-term/          the landing page (src/pages/index.astro, outside the docs layout)
//   /beagle-term/guide/…   the user guide (src/content/docs/guide)
//   /beagle-term/docs/…    the developer docs, rendered from the repository's docs/ folder
// SITE_URL / BASE_PATH let a preview build elsewhere; the deploy workflow uses the defaults.
const site = process.env.SITE_URL ?? 'https://dev.standardbeagle.com';
const base = process.env.BASE_PATH ?? '/beagle-term';

/** The old Docusaurus site served /sitemap.xml; keep that URL answering with the same list. */
const legacySitemap = {
  name: 'legacy-sitemap-xml',
  hooks: {
    /** @param {{ dir: URL }} args */
    'astro:build:done': async ({ dir }) => {
      const from = new URL('sitemap-0.xml', dir);
      try {
        await access(from);
        await copyFile(from, new URL('sitemap.xml', dir));
      } catch {
        // No sitemap (no `site` configured): nothing to mirror.
      }
    },
  },
};

export default defineConfig({
  site,
  base,
  trailingSlash: 'ignore',
  // Starlight turns on prefetch-all, which ships a script to every page; the landing page is meant to have none.
  prefetch: false,
  // Astro does not prefix a redirect's destination with `base`.
  redirects: Object.fromEntries(Object.entries(redirects).map(([from, to]) => [from, `${base}${to}`])),
  markdown: {
    // Astro 7's default Markdown processor is Sätteri; the docs need a remark plugin, so they use the
    // unified processor. MDX inherits it.
    processor: unified({
      remarkPlugins: [
      [
        remarkRepoDocs,
        {
          docsDir: fileURLToPath(new URL('../docs', import.meta.url)),
          base,
          prefix: 'docs',
          repoUrl: brand.repoUrl,
        },
      ],
      [remarkFilms, { filmsDir: fileURLToPath(new URL('./public/films', import.meta.url)), base }],
    ],
    }),
  },
  integrations: [
    starlight({
      title: brand.name,
      description: brand.description,
      // Logo and favicon are the repository's own files (assets/icon/), named in src/brand/brand.mjs;
      // the accent colours are in src/brand/brand.css.
      // No alt: the site title beside it already says the name (a repeated alt is redundant to a screen reader).
      logo: { src: brand.assets.logo },
      favicon: '/favicon.svg',
      customCss: ['./src/brand/brand.css', './src/styles/custom.css'],
      social: [
        { icon: 'github', label: 'GitHub', href: brand.repoUrl },
        { icon: 'download', label: 'Releases', href: brand.releasesUrl },
      ],
      editLink: { baseUrl: `${brand.repoUrl}/edit/main/site/` },
      lastUpdated: false,
      head: [
        { tag: 'link', attrs: { rel: 'apple-touch-icon', href: `${base}/apple-touch-icon.png` } },
        { tag: 'meta', attrs: { property: 'og:image', content: `${site}${base}/og/beagle-term.png` } },
        { tag: 'meta', attrs: { property: 'og:image:width', content: '1200' } },
        { tag: 'meta', attrs: { property: 'og:image:height', content: '630' } },
        { tag: 'meta', attrs: { name: 'twitter:image', content: `${site}${base}/og/beagle-term.png` } },
      ],
      plugins: [
        starlightLinksValidator({
          // Links to the landing page and the redirect stubs are pages Astro builds outside the docs
          // collection, which the validator does not know about.
          exclude: [`${base}/`, `${base}`, `${base}/llms.txt`, `${base}/llms-full.txt`],
          errorOnRelativeLinks: false,
        }),
      ],
      sidebar: [
        {
          label: 'User guide',
          items: [
            { label: 'Overview', link: '/guide/' },
            {
              label: 'Start here',
              items: ['download', 'guide/install', 'guide/managed-computers', 'guide/first-session', 'guide/first-agent', 'guide/inbox'],
            },
            {
              label: 'Core features',
              items: [
                'guide/features/desktops-and-command-bar',
                'guide/features/persistence',
                'guide/features/remoting',
                'guide/features/file-transfer',
                'guide/features/port-forwarding',
                'guide/features/live-output',
                'guide/features/styling-output',
                'guide/features/bash',
                'guide/features/background-and-dock',
                'guide/features/services',
                'guide/features/notifications-and-status-bar',
                'guide/features/secrets',
                'guide/features/your-own-commands',
                'guide/features/http-requests',
                'guide/features/coding-agents',
                'guide/features/agents-in-beagleterm',
                'guide/features/phone-access',
              ],
            },
            { label: 'Agents', collapsed: true, items: ['guide/agents/plugin'] },
            {
              label: 'Reference',
              collapsed: true,
              items: [
                'guide/reference/bctl',
                'guide/reference/mcp-tools',
                'guide/reference/auto-update',
                'guide/reference/environment',
                'guide/reference/problem-report',
                'guide/reference/limitations',
              ],
            },
            { label: 'Help', items: ['guide/troubleshooting', 'guide/faq', 'privacy'] },
          ],
        },
        {
          label: 'Use cases',
          collapsed: true,
          items: [{ label: 'All use cases', link: '/use/' }, 'use/tmux-for-windows'],
        },
        {
          label: 'Compare',
          collapsed: true,
          items: [
            { label: 'Overview', link: '/compare/' },
            'compare/tmux-zellij',
            'compare/warp',
            'compare/herdr',
            'compare/rex',
            'compare/agent-clis',
            'compare/terminals',
            'compare/multiplexers',
            'compare/shells',
          ],
        },
        {
          // Autogenerated from the repository's docs/ folders, as Docusaurus' sidebar was; a page's
          // `sidebar_position` / `sidebar_label` still order and name it. Starlight matches `directory`
          // against an entry's file path relative to src/content/docs, which for these is `../docs/…`.
          label: 'Developer docs',
          collapsed: true,
          items: [
            { label: 'Introduction', link: '/docs/' },
            'docs/domain-dictionary',
            { label: 'Getting started', collapsed: true, items: [{ autogenerate: { directory: '../docs/getting-started' } }] },
            { label: 'Features', collapsed: true, items: [{ autogenerate: { directory: '../docs/features' } }] },
            { label: 'States', collapsed: true, items: [{ autogenerate: { directory: '../docs/states' } }] },
            { label: 'Guides', collapsed: true, items: [{ autogenerate: { directory: '../docs/guides' } }] },
            { label: 'Plugins', collapsed: true, items: [{ autogenerate: { directory: '../docs/plugins' } }] },
            { label: 'API', collapsed: true, items: [{ autogenerate: { directory: '../docs/api' } }] },
            { label: 'Protocols', collapsed: true, items: [{ autogenerate: { directory: '../docs/protocols' } }] },
            { label: 'Architecture', collapsed: true, items: [{ autogenerate: { directory: '../docs/architecture' } }] },
            { label: 'Stories', collapsed: true, items: [{ autogenerate: { directory: '../docs/stories' } }] },
            { label: 'Release', collapsed: true, items: [{ autogenerate: { directory: '../docs/release' } }] },
            {
              label: 'Operations',
              collapsed: true,
              items: ['docs/auto-update', 'docs/current-source-security-verification'],
            },
          ],
        },
      ],
    }),
    brandAssets({
      root: new URL('./', import.meta.url),
      files: {
        '/favicon.svg': brand.assets.favicon,
        '/apple-touch-icon.png': brand.assets.appleTouch,
        '/og/standard-beagle-logo.png': brand.assets.logoPng,
      },
    }),
    legacySitemap,
    // Last: it weighs what the others have written.
    publishedFilms(),
  ],
});
