import type { APIRoute } from 'astro';
import { getCollection } from 'astro:content';

// Every docs page, as the Markdown it is written in, in one file.
export const GET: APIRoute = async () => {
  const docs = (await getCollection('docs')).sort((a, b) => a.id.localeCompare(b.id));
  const body = docs.map((d) => `# ${d.data.title}\n\n${(d.body ?? '').trim()}\n`).join('\n---\n\n');
  return new Response(body, { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
};
