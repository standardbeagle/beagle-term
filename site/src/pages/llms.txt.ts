import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';
import { brand } from '../brand/brand.mjs';

// llms.txt: a plain-text index of the docs for language-model readers (https://llmstxt.org).
// Built from the same collection as the pages, so it cannot drift from them.
export const GET: APIRoute = async ({ site }) => {
  const base = (import.meta.env.BASE_URL ?? '/').replace(/\/?$/, '/');
  const origin = site ? site.origin : '';
  const docs = (await getCollection('docs')).sort((a, b) => a.id.localeCompare(b.id));
  const section = (heading: string, owns: (id: string) => boolean) => [
    `## ${heading}`,
    '',
    ...docs.filter((d) => owns(d.id)).map((d) => {
      const slug = d.id === 'index' ? '' : d.id.replace(/\/index$/, '') + '/';
      const desc = d.data.description ? `: ${d.data.description}` : '';
      return `- [${d.data.title}](${origin}${base}${slug})${desc}`;
    }),
    '',
  ];
  const lines = [
    '# BeagleTerm',
    '',
    `> ${brand.description}`,
    '',
    ...section('User guide', (id) => id === 'guide' || id.startsWith('guide/')),
    ...section('Developer docs', (id) => id === 'docs' || id.startsWith('docs/')),
    '',
    'The full text of every page is at llms-full.txt.',
    '',
  ];
  return new Response(lines.join('\n'), { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
};
