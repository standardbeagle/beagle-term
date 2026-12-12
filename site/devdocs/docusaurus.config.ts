import {themes as prismThemes} from 'prism-react-renderer';

/** @type {import('@docusaurus/types').Config} */
const config = {
  title: 'BeagleTerm',
  tagline: 'A modern PowerShell terminal with rich UI widgets and AI integration',
  favicon: 'img/favicon.ico',
  // Served by the org's GitHub Pages under its custom domain, at /beagle-term/ like the other
  // project sites (agnt, slop-mcp, tman). With baseUrl '/', every page there was the 404 page.
  url: 'https://dev.standardbeagle.com',
  baseUrl: '/beagle-term/',
  organizationName: 'standardbeagle',
  projectName: 'beagle-term',

  // Disable broken link check for now
  onBrokenLinks: 'ignore',
  markdown: {
    // `.md` files are plain CommonMark, `.mdx` files are MDX. docs/ is written for the repo's
    // readers first, and MDX refuses the `<`, `{` and HTML fragments plain Markdown allows.
    format: 'detect',
    hooks: {
      onBrokenMarkdownLinks: 'ignore',
    },
  },

  presets: [
    [
      'classic',
      {
        docs: {
          path: '../../docs',
          sidebarPath: './sidebars.ts',
          editUrl: 'https://github.com/standardbeagle/beagle-term/tree/main/site/devdocs/',
          routeBasePath: 'docs',
          // Design records (specs, review rounds, change logs) live beside the docs for the repo's
          // readers, not the site's: they are plain Markdown with `<`, `{` and HTML fragments that
          // MDX refuses, and they describe work in progress rather than the shipped product.
          exclude: ['design/**', 'README.md'],
        },
        theme: {
          customCss: './src/css/custom.css',
        },
      },
    ],
  ],

  themeConfig:
    {
      image: 'img/beagle-term-social-card.png',
      navbar: {
        title: 'BeagleTerm',
        logo: {
          alt: 'BeagleTerm Logo',
          src: 'img/logo.svg',
        },
        items: [
          {
            type: 'docSidebar',
            sidebarId: 'tutorialSidebar',
            position: 'left',
            label: 'Documentation',
          },
          {
            to: '/docs/api/overview',
            label: 'API Reference',
            position: 'left',
          },
          {
            // The user guide (site/guide) is a separate Astro site deployed under this one (deploy-docs.yml).
            href: 'https://dev.standardbeagle.com/beagle-term/guide/',
            label: 'User guide',
            position: 'left',
          },
          {
            href: 'https://github.com/standardbeagle/beagle-term',
            label: 'GitHub',
            position: 'right',
          },
        ],
      },
      footer: {
        style: 'dark',
        copyright: `Copyright © ${new Date().getFullYear()} BeagleTerm. Built with Docusaurus.`,
      },
      prism: {
        theme: prismThemes.github,
        darkTheme: prismThemes.dracula,
        additionalLanguages: ['powershell', 'csharp', 'go', 'python', 'typescript', 'java'],
      },
      colorMode: {
        defaultMode: 'dark',
        disableSwitch: false,
        respectPrefersColorScheme: true,
      },
    },
};

export default config;
