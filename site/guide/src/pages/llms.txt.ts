import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';

// llms.txt: a plain-text index of the docs for language-model readers (https://llmstxt.org).
// Built from the same collection as the pages, so it cannot drift from them.
export const GET: APIRoute = async ({ site }) => {
  const base = (import.meta.env.BASE_URL ?? '/').replace(/\/?$/, '/');
  const origin = site ? site.origin : '';
  const docs = (await getCollection('docs')).sort((a, b) => a.id.localeCompare(b.id));
  const lines = [
    '# BeagleTerm',
    '',
    '> A desktop terminal with persistent sessions, remoting with file transfer and automatic port forwarding, live interactive output, cross-platform bash, a dock for background work, and built-in coding agents.',
    '',
    '## Docs',
    '',
    ...docs.map((d) => {
      const slug = d.id === 'index' ? '' : d.id.replace(/\/index$/, '') + '/';
      const desc = d.data.description ? `: ${d.data.description}` : '';
      return `- [${d.data.title}](${origin}${base}${slug})${desc}`;
    }),
    '',
    'The full text of every page is at llms-full.txt.',
    '',
  ];
  return new Response(lines.join('\n'), { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
};
