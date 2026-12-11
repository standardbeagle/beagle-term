// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL view; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { ZOOM_STORAGE_KEY } from '../term-zoom';
import { WRAP_STORAGE_KEY } from '../term-wrap';
import TerminalView from './TerminalView.svelte';

function fakeTransport(sent: string[]) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string): Promise<RpcOutcome<T>> => {
      sent.push(method);
      return { ok: true, value: (method === 'screen:watch' ? { watchId: 'w-1' } : {}) as T };
    },
    on: <T,>(type: string, h: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(h as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(h as (p: unknown) => void);
    },
    onLink: () => () => {},
    linkStatus: () => 'connected'
  };
  return { transport, emit: (type: string, p: unknown) => subs.get(type)?.forEach((h) => h(p)) };
}

let mounted: Record<string, unknown> | null = null;

beforeEach(() => localStorage.clear());
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  localStorage.clear();
});

async function render(sent: string[], snapshot: Record<string, unknown> = {}, scopes: string[] = ['observe', 'respond']) {
  const t = fakeTransport(sent);
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(TerminalView as never, {
    target: host,
    props: { transport: t.transport, target: { processId: 'p-1', sessionManagerId: null, agent: 'claude' }, name: 'claude', scopes, onclose: () => {} }
  }) as Record<string, unknown>;
  await vi.waitFor(() => expect(sent).toContain('screen:watch'));
  t.emit('screen:event', { watchId: 'w-1', event: { type: 'snapshot', cols: 120, rows: 30, lines: ['hello'], seq: 1, ...snapshot } });
  await vi.waitFor(async () => {
    await tick();
    if (!host.querySelector('[data-testid="watch-screen"]')) throw new Error('no screen yet');
  });
  return host;
}

const screenOf = (host: HTMLElement) => host.querySelector('[data-testid="watch-screen"]') as HTMLElement;
const button = (host: HTMLElement, id: string) => host.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement;

describe('the phone terminal’s text size (the exact grid)', () => {
  beforeEach(() => localStorage.setItem(WRAP_STORAGE_KEY, 'grid'));

  it('A+/A−/Fit change the text size, remember it on this device, and never send the terminal anything', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    expect(screenOf(host).hasAttribute('data-fit')).toBe(true);
    expect(button(host, 'watch-zoom-out').disabled).toBe(true);

    button(host, 'watch-zoom-in').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('8.0');
    button(host, 'watch-zoom-in').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('9.0');
    expect(localStorage.getItem(ZOOM_STORAGE_KEY)).toBe('9');

    button(host, 'watch-zoom-out').click();
    await tick();
    expect(screenOf(host).getAttribute('data-font-px')).toBe('8.0');

    button(host, 'watch-zoom-fit').click();
    await tick();
    expect(screenOf(host).hasAttribute('data-fit')).toBe(true);
    expect(localStorage.getItem(ZOOM_STORAGE_KEY)).toBeNull();

    // The desktop keeps its size: the view drew its cols×rows and asked for nothing but the watch.
    expect(screenOf(host).getAttribute('data-cols')).toBe('120');
    expect(screenOf(host).getAttribute('data-rows')).toBe('30');
    expect(sent).toEqual(['screen:watch']);
  });

  it('opens at the size this device last chose', async () => {
    localStorage.setItem(ZOOM_STORAGE_KEY, '14');
    const host = await render([]);
    expect(screenOf(host).getAttribute('data-font-px')).toBe('14.0');
    expect(screenOf(host).hasAttribute('data-fit')).toBe(false);
  });
});

describe('the phone terminal wraps lines', () => {
  const LONG = { cols: 20, rows: 4, lines: ['$ echo aaaaaaaaaaaaa', 'aaaaaaaaaa and more', '$', ''], wrapped: [1],
    cursor: { row: 2, col: 2, visible: true } };

  it('by default: a soft-wrapped line is one line at the phone’s width, at a readable size, and nothing is sent', async () => {
    const sent: string[] = [];
    const host = await render(sent, LONG);
    expect(screenOf(host).getAttribute('data-wrap')).toBe('true');
    expect(screenOf(host).getAttribute('data-font-px')).toBe('13.0');
    const lines = [...host.querySelectorAll('.line')] as HTMLElement[];
    expect(lines.map((l) => l.textContent)).toEqual(['$ echo aaaaaaaaaaaaaaaaaaaaaaa and more', '$  ']);
    expect(lines[1].querySelector('.cursor-cell')).not.toBeNull();
    expect(host.querySelector('[data-testid="watch-zoom-fit"]')).toBeNull();
    expect(sent).toEqual(['screen:watch']);
  });

  it('the toggle shows the exact grid, row for row, and is remembered on this device', async () => {
    const host = await render([], LONG);
    button(host, 'watch-wrap-toggle').click();
    await tick();
    expect(screenOf(host).getAttribute('data-wrap')).toBe('false');
    expect(host.querySelectorAll('.row')).toHaveLength(4);
    expect(localStorage.getItem(WRAP_STORAGE_KEY)).toBe('grid');
  });

  it('a full-screen program (the alternate screen) is always the grid', async () => {
    const host = await render([], { ...LONG, alt: true });
    expect(screenOf(host).getAttribute('data-wrap')).toBe('false');
    expect(button(host, 'watch-wrap-toggle').disabled).toBe(true);
  });
});

describe('links on the phone terminal', () => {
  it('a web address is a link that opens in the browser; a path opens a sheet to copy it or add it to the message', async () => {
    const host = await render([], { cols: 80, rows: 3, lines: ['see https://example.com/docs', 'at src/app.ts:42', ''] });
    const url = host.querySelector('[data-testid="watch-link"]') as HTMLAnchorElement;
    expect(url.getAttribute('href')).toBe('https://example.com/docs');
    expect(url.target).toBe('_blank');
    expect(url.rel).toContain('noopener');

    const path = host.querySelector('[data-testid="watch-path"]') as HTMLAnchorElement;
    expect(path.dataset.path).toBe('src/app.ts');
    path.click();
    await tick();
    expect(host.querySelector('[data-testid="path-sheet-path"]')?.textContent).toBe('src/app.ts:42');

    (host.querySelector('[data-testid="path-sheet-insert"]') as HTMLButtonElement).click();
    await tick();
    expect((host.querySelector('[data-testid="terminal-compose"]') as HTMLTextAreaElement).value).toBe('src/app.ts:42');
    expect(host.querySelector('[data-testid="path-sheet"]')).toBeNull();
  });

  it('Download on a tapped path opens the Files sheet with the path (no line) filled in, ready to save', async () => {
    const host = await render([], { cols: 80, rows: 2, lines: ['at src/app.ts:42', ''] }, ['observe', 'respond', 'files']);
    (host.querySelector('[data-testid="watch-path"]') as HTMLAnchorElement).click();
    await tick();
    (host.querySelector('[data-testid="path-sheet-download"]') as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="path-sheet"]')).toBeNull();
    expect((host.querySelector('[data-testid="mobile-files-path"]') as HTMLInputElement).value).toBe('src/app.ts');
  });

  it('without the files scope, Download leads to how to turn it on', async () => {
    const host = await render([], { cols: 80, rows: 2, lines: ['at src/app.ts:42', ''] });
    (host.querySelector('[data-testid="watch-path"]') as HTMLAnchorElement).click();
    await tick();
    (host.querySelector('[data-testid="path-sheet-download"]') as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="mobile-files-off"]')).not.toBeNull();
  });

  it('the Links button lists the screen’s links, newest first; choosing one shows what the shared model offers', async () => {
    const host = await render([], { cols: 80, rows: 3, lines: ['see https://example.com/docs', 'at src/app.ts:42', ''] });
    button(host, 'watch-links').click();
    await tick();
    const items = [...host.querySelectorAll('[data-testid="links-sheet-item"]')].map((b) => b.textContent?.trim());
    expect(items).toEqual(['Filesrc/app.ts:42', 'Linkhttps://example.com/docs']);

    (host.querySelectorAll('[data-testid="links-sheet-item"]')[1] as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="link-sheet"]')).not.toBeNull();
    const actions = [...host.querySelectorAll('[data-testid="link-sheet"] .action')].map((b) => b.textContent?.trim());
    expect(actions).toEqual(['Open in browser', 'Copy link']);
  });

  it('pressing and holding an address opens its sheet instead of the browser’s menu', async () => {
    const host = await render([], { cols: 80, rows: 2, lines: ['see https://example.com/docs', ''] });
    const url = host.querySelector('[data-testid="watch-link"]') as HTMLAnchorElement;
    const held = new MouseEvent('contextmenu', { bubbles: true, cancelable: true });
    url.dispatchEvent(held);
    await tick();
    expect(held.defaultPrevented).toBe(true);
    expect(host.querySelector('[data-testid="path-sheet-path"]')?.textContent).toBe('https://example.com/docs');
  });
});
