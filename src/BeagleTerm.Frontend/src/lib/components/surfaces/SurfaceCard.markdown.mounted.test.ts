// @vitest-environment jsdom
// jsdom, not happy-dom: happy-dom keeps only the last top-level node of a multi-node {@html}.
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('$lib/stores/process.svelte', () => ({ processStore: { sendInput: vi.fn() } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: vi.fn() }));

import { mount, unmount, tick } from 'svelte';
import SurfaceCard from './SurfaceCard.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';
import cardSource from './SurfaceCard.svelte?raw';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

// From the project root (vitest's cwd): under the vmThreads pool import.meta.url is not a file: URL,
// and a ?raw import of a .css file comes back empty because the config disables CSS processing.
const globalCss = readFileSync(resolve(process.cwd(), 'src/styles/global.css'), 'utf8');

// A report an agent posted: sections, a table with long cells, a bulleted list, code spans.
const REPORT = [
  '# Harness failures',
  '',
  'This report covers failures caused by the harness.',
  '',
  '## Classes',
  '',
  '| # | Class | Cost |',
  '|---|---|---|',
  '| A | Subagents blocking on long runs, polling every 20s or more | about 8,800 min |',
  '| B | `pkill -f` killing its own shell | each lost a step |',
  '',
  '## Merged',
  '',
  '- #251 bounded Docker probe',
  '- #252 lease retry',
].join('\n');

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  surfaces.reset();
});

describe('SurfaceCard: a markdown report', () => {
  it('copies a code block with its Copy button, and says so', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
    await markdownRenderer.ensure();
    surfaces.changed({
      sessionId: 'sm1',
      surface: { id: 'code', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', state: 'fresh', seq: 1, title: 'Code', actions: [], data: { markdown: '```\ngit status\n```' } },
    });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(SurfaceCard, { target: host, props: { surface: surfaces.get('sm1', 'p1', 'code')! } });
    await tick();
    const button = host.querySelector<HTMLButtonElement>('.md [data-action="copy"]')!;
    button.click();
    await vi.waitFor(() => expect(button.textContent).toBe('Copied'));
    expect(writeText).toHaveBeenCalledExactlyOnceWith('git status');
  });

  it('renders the document structure: headings, a wrapped table, a list and code spans', async () => {
    await markdownRenderer.ensure();
    surfaces.changed({
      sessionId: 'sm1',
      surface: { id: 'report', ownerProcessId: 'p1', kind: 'markdown', placement: 'panel', state: 'fresh', seq: 1, title: 'Report', actions: [], data: { markdown: REPORT } },
    });
    host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(SurfaceCard, { target: host, props: { surface: surfaces.get('sm1', 'p1', 'report')! } });
    await tick();

    const md = host.querySelector('.md')!;
    expect(md).not.toBeNull();
    expect(host.querySelector('pre.plain')).toBeNull();
    expect([...md.querySelectorAll('h2')].map((h) => h.textContent)).toEqual(['Classes', 'Merged']);
    const table = md.querySelector('.md-table > table')!;
    expect(table).not.toBeNull();
    expect([...table.querySelectorAll('thead th')].map((th) => th.textContent)).toEqual(['#', 'Class', 'Cost']);
    expect(table.querySelectorAll('tbody tr')).toHaveLength(2);
    expect(table.querySelector('tbody code')?.textContent).toBe('pkill -f');
    expect([...md.querySelectorAll('ul > li')].map((li) => li.textContent)).toEqual(['#251 bounded Docker probe', '#252 lease retry']);
  });

  // jsdom computes no layout, so the typography is pinned at its source: these are the rules whose
  // absence made a report read as a terminal dump (the mono UI face, zero-padded borderless cells,
  // and lists left with the global reset's zero indent).
  it('sets the document in a proportional face at a readable measure, with real table and list styling', () => {
    const style = cardSource.slice(cardSource.indexOf('<style>'));
    const block = (selector: string) => {
      const at = style.indexOf(`  ${selector} {`);
      expect(at, selector).toBeGreaterThan(-1);
      return style.slice(at, style.indexOf('}', at));
    };
    const doc = block('.md');
    expect(doc).toMatch(/font-family:\s*var\(--font-doc\)/);
    expect(globalCss).toMatch(/--font-doc:[^;]*sans-serif;/);
    expect(style).toMatch(/max-width:\s*8\dch/);
    const cells = block('.md :global(td)');
    expect(cells).toMatch(/white-space:\s*normal/);
    expect(cells).toMatch(/border:/);
    expect(cells).toMatch(/padding:/);
    expect(block('.md :global(.md-table)'), 'a second scroller').not.toMatch(/overflow/);
    expect(block('.md :global(ul)')).toMatch(/list-style:\s*disc/);
    expect(block('.md :global(code)')).toMatch(/font-family:\s*var\(--font-mono\)/);
  });
});
