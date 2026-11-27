// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// SITE_URL / BASE_PATH are set by the deploy workflow once the public home of the docs is decided.
export default defineConfig({
  site: process.env.SITE_URL ?? 'http://localhost:4321',
  base: process.env.BASE_PATH ?? '/',
  integrations: [
    starlight({
      title: 'BeagleTerm',
      description:
        'A desktop terminal with persistent sessions, remoting with file transfer and automatic port forwarding, live interactive output, cross-platform bash, a dock for background work, and built-in coding agents.',
      logo: { src: './src/assets/logo.svg' },
      favicon: '/favicon.svg',
      customCss: ['./src/styles/custom.css'],
      social: [
        { icon: 'github', label: 'Releases', href: 'https://github.com/standardbeagle/beagle-term-releases' },
      ],
      sidebar: [
        { label: 'Start here', items: ['install', 'first-session'] },
        {
          label: 'Core features',
          items: [
            'features/persistence',
            'features/remoting',
            'features/file-transfer',
            'features/port-forwarding',
            'features/live-output',
            'features/bash',
            'features/background-and-dock',
            'features/coding-agents',
          ],
        },
        {
          label: 'Compare',
          items: ['compare/overview', 'compare/terminals', 'compare/multiplexers', 'compare/shells', 'compare/agent-clis'],
        },
        { label: 'Reference', items: ['reference/auto-update', 'reference/environment', 'reference/problem-report', 'reference/limitations'] },
      ],
    }),
  ],
});
