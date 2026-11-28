// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widgets; force Svelte's client build (see WidgetPanel.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/stores/messages', () => ({
  send: () => {},
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));
const sessionManagers = new Map<string, Record<string, unknown>>();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: (id: string) => sessionManagers.get(id) }
}));

import { mount, unmount, tick } from 'svelte';
import CodeIntelEmpty from './CodeIntelEmpty.svelte';
import CodeSummaryWidget from './CodeSummaryWidget.svelte';
import ModuleMapWidget from './ModuleMapWidget.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  mounted = null;
  host = null;
  sessionManagers.clear();
});

function fakeClient(over: Record<string, unknown> = {}) {
  return {
    target: { sessionManagerId: 'sm-1', root: '/work/app' },
    connected: true,
    summary: vi.fn(async () => ({ ok: true, value: { available: false, reason: 'nope', operations: [] } })),
    modules: vi.fn(async () => ({ ok: true, value: { available: true, nodes: [], edges: [] } })),
    ...over
  };
}

const text = (el: HTMLElement) => el.textContent?.replace(/\s+/g, ' ').trim() ?? '';

describe('CodeIntelEmpty', () => {
  it('shows the reason and hint quietly, as a status, with a retry', async () => {
    const onRetry = vi.fn();
    const el = render(CodeIntelEmpty, { reason: 'indexing', hint: 'lci is indexing 120 of 400 files.', onRetry });
    await tick();
    const status = el.querySelector('[role="status"]');
    expect(status).not.toBeNull();
    expect(el.querySelector('[role="alert"]')).toBeNull();
    expect(text(el)).toContain('This project is still being indexed.');
    expect(el.querySelector('.hint')?.textContent).toBe('lci is indexing 120 of 400 files.');
    expect(text(el)).not.toContain('indexing Check');
    (el.querySelector('button') as HTMLButtonElement).click();
    expect(onRetry).toHaveBeenCalledOnce();
  });

  it('without a reason it says what is missing and where, and no button without a retry', async () => {
    const el = render(CodeIntelEmpty, { host: 'box' });
    await tick();
    expect(text(el)).toBe('Code intelligence is not available on box.');
    expect(el.querySelector('button')).toBeNull();
  });
});

describe('CodeSummaryWidget', () => {
  it('an unavailable reply renders the empty state, not an error', async () => {
    const el = render(CodeSummaryWidget, {
      data: { available: false, reason: 'noProvider', hint: 'Install lci to index this project.' },
      client: fakeClient()
    });
    await tick();
    expect(text(el)).toContain('No code intelligence provider is installed.');
    expect(el.querySelector('.hint')?.textContent).toBe('Install lci to index this project.');
    expect(el.querySelector('[role="alert"]')).toBeNull();
  });

  it('empty data is a loading placeholder', async () => {
    const el = render(CodeSummaryWidget, { data: {}, client: fakeClient() });
    await tick();
    expect(el.querySelector('[role="status"]')).not.toBeNull();
    expect(text(el).toLowerCase()).toContain('loading');
  });

  it('renders languages, entry points and modules; an entry point opens its file', async () => {
    const onOpen = vi.fn();
    const el = render(CodeSummaryWidget, {
      data: {
        available: true, root: '/work/app', files: 12, symbols: 80, loc: 1200,
        languages: [{ name: 'TypeScript', files: 10, loc: 1000 }, { name: 'CSS', files: 2, loc: 200 }],
        entryPoints: [{ name: 'main', path: 'src/main.ts', line: 4, kind: 'main' }],
        entryPointConfidence: 'heuristic',
        modules: [
          { path: 'src/lib', name: 'lib', language: 'ts', files: 8, symbols: 60, loc: 900, summary: 'Stores and widgets' },
          { path: '', name: '(root)', language: '', files: 1, symbols: 2, loc: 20, summary: '' }
        ],
        moduleCount: 5,
        text: 'A terminal.'
      },
      client: fakeClient(),
      onOpen
    });
    await tick();
    expect(text(el)).toContain('TypeScript');
    expect(text(el)).toContain('Stores and widgets');
    expect(text(el)).toContain('A terminal.');
    const entry = [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('main'));
    entry!.click();
    expect(onOpen).toHaveBeenCalledWith('src/main.ts', 4);
    expect(text(el)).toContain('guessed');
    expect(text(el)).toContain('(root)');
    expect(text(el)).toContain('ts · 8 files');
    expect(text(el)).toContain('2 of 5');
  });
});

describe('ModuleMapWidget', () => {
  it('an unavailable reply renders the empty state', async () => {
    const el = render(ModuleMapWidget, {
      data: { available: false, reason: "no indexed files under 'nope'" },
      client: fakeClient()
    });
    await tick();
    expect(text(el)).toContain("no indexed files under 'nope'");
  });

  it('a graph with no modules says so', async () => {
    const el = render(ModuleMapWidget, { data: { available: true, nodes: [], edges: [] }, client: fakeClient() });
    await tick();
    expect(text(el)).toContain('No modules found');
  });

  it('draws one node per module, and a kind toggle persists through onData', async () => {
    const onData = vi.fn();
    const data = {
      available: true,
      nodes: [
        { id: '', path: '', name: '(root)', language: 'ts', files: 1, symbols: 1, loc: 10 },
        { id: 'b', path: 'b', name: 'b', language: 'ts', files: 1, symbols: 1, loc: 20 }
      ],
      edges: [{ from: '', to: 'b', kind: 'import', weight: 1 }, { from: 'b', to: '', kind: 'call', weight: 1 }]
    };
    const el = render(ModuleMapWidget, { data, client: fakeClient(), onData });
    await tick();
    expect(el.querySelectorAll('g.node')).toHaveLength(2);
    expect(el.querySelectorAll('path.edge')).toHaveLength(2);
    expect(text(el)).toContain('(root)');
    const calls = [...el.querySelectorAll('button')].find((b) => b.textContent?.includes('calls'))!;
    calls.click();
    expect(onData).toHaveBeenCalledWith(expect.objectContaining({ kinds: 'import' }));
  });
});
