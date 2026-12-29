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
import { resolveFormats, useFormats } from '$lib/utils/formats.svelte';

const COMMANDS = {
  agent: 'claude',
  common: [
    { name: 'clear', description: 'Start a new conversation', source: 'builtin' },
    { name: 'compact', description: 'Summarize the conversation', source: 'builtin' }
  ],
  available: [{ name: 'fix-issue', description: 'Fix a GitHub issue', source: 'user' }],
  truncated: false
};

/** What a send waits for before it is answered (null: nothing). */
let held: Promise<void> | null = null;
/** The window that holds the terminal: a line without its name is refused. */
let heldBy: string | null = null;
const payloads: Array<{ method: string; payload: Record<string, unknown> }> = [];

function fakeTransport(sent: string[]) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string, payload?: unknown): Promise<RpcOutcome<T>> => {
      sent.push(method);
      payloads.push({ method, payload: (payload ?? {}) as Record<string, unknown> });
      if (method === 'screen:commands') return { ok: true, value: COMMANDS as T };
      if (held && method !== 'screen:watch') await held;
      if (method === 'msg:send' && heldBy && !(payload as { force?: string })?.force)
        return { ok: true, value: { status: 'refused', reason: 'held', holderClientId: heldBy } as T };
      if (method === 'msg:send') return { ok: true, value: { status: 'delivered' } as T };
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
let emit: ReturnType<typeof fakeTransport>['emit'];

beforeEach(() => {
  localStorage.clear();
  payloads.length = 0;
  held = null;
  heldBy = null;
});
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  localStorage.clear();
});

async function render(sent: string[], snapshot: Record<string, unknown> = {}, scopes: string[] = ['observe', 'respond'], times: Record<string, unknown> = {}) {
  const t = fakeTransport(sent);
  emit = t.emit;
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(TerminalView as never, {
    target: host,
    props: { transport: t.transport, target: { processId: 'p-1', sessionManagerId: null, agent: 'claude' }, name: 'claude', scopes, onclose: () => {}, ...times }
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

describe('the console opened on the phone', () => {
  it('has the console\'s icon in its header, its state a badge; another terminal has none', async () => {
    const it1 = await render([], { state: 'needs-input' }, undefined, { console: true, name: 'Console · buildhost1' });
    const icon = it1.querySelector<HTMLElement>('[data-testid="console-icon"]');
    expect(icon?.dataset.badge).toBe('needs');
    expect(it1.textContent).toContain('Console · buildhost1');
  });

  it('a plain terminal keeps its ring', async () => {
    expect((await render([], { state: 'needs-input' })).querySelector('[data-testid="console-icon"]')).toBeNull();
  });
});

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

describe('the phone terminal’s key bar', () => {
  const typed = () => payloads.filter((p) => p.method === 'screen:input').map((p) => atob(String(p.payload.data)));

  it('always shows Enter, keeps the rest behind ⋯ when they do not fit, and sends what each key means', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    const keys = host.querySelector('[data-testid="terminal-keys"]') as HTMLElement;
    const row = () => Array.from(keys.querySelectorAll('button')).map((b) => b.dataset.key);
    // Unmeasured (no layout here): just ⋯ and Enter — Enter is never the one left out.
    expect(row().at(-1)).toBe('enter');
    expect(row()).toContain('more');

    button(host, 'terminal-keys-toggle').click();
    await tick();
    const more = host.querySelector('[data-testid="terminal-keys-more"]') as HTMLElement;
    expect(more).not.toBeNull();
    expect(button(host, 'terminal-keys-toggle').getAttribute('aria-expanded')).toBe('true');
    (more.querySelector('[data-key="esc"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(typed()).toEqual(['\x1b']));
    // Keys are disabled while a send is in flight: Enter once the first has landed.
    await vi.waitFor(async () => {
      await tick();
      expect((keys.querySelector('[data-key="enter"]') as HTMLButtonElement).disabled).toBe(false);
    });
    (keys.querySelector('[data-key="enter"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(typed()).toEqual(['\x1b', '\r']));
    // A press is counted on the device (Enter is pinned, so it is not).
    expect(JSON.parse(localStorage.getItem('beagle.mobile.keyUsage') ?? '{}')).toEqual({ esc: 1 });
  });

  it('Ctrl opens a menu: one tap on a combination sends its control byte and closes it', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    button(host, 'terminal-keys-toggle').click();
    await tick();
    const ctrl = host.querySelector('[data-testid="terminal-keys-more"] [data-key="ctrl"]') as HTMLButtonElement;
    ctrl.click();
    await tick();
    expect(ctrl.getAttribute('aria-expanded')).toBe('true');
    const menu = host.querySelector('[data-testid="terminal-ctrl-menu"]') as HTMLElement;
    expect(menu).not.toBeNull();
    // The common ones first, labelled; then the rest of the alphabet.
    const chs = Array.from(menu.querySelectorAll('[data-testid="terminal-ctrl"]')).map((b) => (b as HTMLElement).dataset.ch);
    expect(chs.slice(0, 3)).toEqual(['C', 'D', 'R']);
    expect(chs).toContain('Q');
    expect(new Set(chs).size).toBe(chs.length);
    // Opening it sends nothing.
    expect(typed()).toEqual([]);

    (menu.querySelector('[data-ch="R"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(typed()).toEqual(['\x12']));
    await tick();
    expect(host.querySelector('[data-testid="terminal-ctrl-menu"]')).toBeNull();
    expect(JSON.parse(localStorage.getItem('beagle.mobile.ctrlUsage') ?? '{}')).toEqual({ R: 1 });
  });

  it('the Ctrl menu closes on ✕ and on Esc without sending anything', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    button(host, 'terminal-keys-toggle').click();
    await tick();
    const ctrl = host.querySelector('[data-testid="terminal-keys-more"] [data-key="ctrl"]') as HTMLButtonElement;
    ctrl.click();
    await tick();
    button(host, 'terminal-ctrl-close').click();
    await tick();
    expect(host.querySelector('[data-testid="terminal-ctrl-menu"]')).toBeNull();
    ctrl.click();
    await tick();
    const menu = host.querySelector('[data-testid="terminal-ctrl-menu"]') as HTMLElement;
    menu.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await tick();
    expect(host.querySelector('[data-testid="terminal-ctrl-menu"]')).toBeNull();
    expect(typed()).toEqual([]);
  });
});

/** A touch event with a plain touch list (happy-dom's TouchEvent does not take one). */
function touch(type: string, points: Array<[number, number]>): Event {
  const e = new Event(type, { bubbles: true, cancelable: true });
  Object.defineProperty(e, 'touches', { value: points.map(([clientX, clientY]) => ({ clientX, clientY })) });
  return e;
}

/**
 * A one-finger vertical drag from y0 to y1 in `steps` moves, then a hold before the finger lifts: the moves are
 * dispatched in the same instant, which would otherwise read as a fling and add its notches.
 */
async function swipe(node: Element, y0: number, y1: number, steps = 8, x = 100) {
  node.dispatchEvent(touch('touchstart', [[x, y0]]));
  for (let i = 1; i <= steps; i++) node.dispatchEvent(touch('touchmove', [[x, y0 + ((y1 - y0) * i) / steps]]));
  await new Promise((r) => setTimeout(r, 120));
  node.dispatchEvent(touch('touchmove', [[x, y1]]));
  node.dispatchEvent(touch('touchend', []));
}

describe('a drag on the phone terminal', () => {
  const typed = () => payloads.filter((p) => p.method === 'screen:input').map((p) => atob(String(p.payload.data)));
  const pan = (host: HTMLElement) => host.querySelector('.pan') as HTMLElement;

  it('over a full-screen Claude Code (alt screen, SGR mouse) sends wheel reports, quietly', async () => {
    const sent: string[] = [];
    const host = await render(sent, { alt: true, input: { mouse: 'any', encoding: 'sgr', appCursor: false } });
    expect(screenOf(host).dataset.drag).toBe('wheel');
    await swipe(pan(host), 100, 200); // finger down 100px: earlier content, wheel UP
    // Notches coalesce while a send is in flight, so they arrive in a few requests: wait for all of them.
    await vi.waitFor(() => expect(typed().join('').match(/\x1b\[<64;/g)?.length ?? 0).toBeGreaterThanOrEqual(3));
    expect(typed().join('')).toMatch(/^(\x1b\[<64;\d+;\d+M)+$/);
    const notches = typed().join('').match(/\x1b\[<64;/g)!.length;
    expect(notches).toBeLessThanOrEqual(5);
    // No "Sending…"/"Sent." for a scroll.
    await tick();
    expect(host.querySelector('[data-testid="terminal-status"]')).toBeNull();

    payloads.length = 0;
    await swipe(pan(host), 300, 200);
    await vi.waitFor(() => expect(typed().join('')).toMatch(/^(\x1b\[<65;\d+;\d+M)+$/));
  });

  it('on the alternate screen without mouse reporting sends arrows, in the DECCKM spelling', async () => {
    const sent: string[] = [];
    const host = await render(sent, { alt: true, input: { mouse: 'none', encoding: 'default', appCursor: true } });
    expect(screenOf(host).dataset.drag).toBe('arrows');
    await swipe(pan(host), 300, 200);
    await vi.waitFor(() => expect(typed().join('')).toMatch(/^(\x1bOB)+$/));
  });

  it('in the normal buffer with no mouse reporting sends nothing (it pans), nor from a daemon that does not say', async () => {
    const sent: string[] = [];
    const host = await render(sent, { alt: false, input: { mouse: 'none', encoding: 'default', appCursor: false } });
    expect(screenOf(host).dataset.drag).toBe('none');
    await swipe(pan(host), 100, 300);
    unmount(mounted!);
    mounted = null;
    document.body.innerHTML = '';
    const old = await render([], { alt: true });
    expect(screenOf(old).dataset.drag).toBe('none');
    await swipe(pan(old), 100, 300);
    await tick();
    expect(typed()).toEqual([]);
  });

  it('a tap, a sideways drag and a pinch send nothing', async () => {
    const sent: string[] = [];
    const host = await render(sent, { alt: true, input: { mouse: 'any', encoding: 'sgr', appCursor: false } });
    const p = pan(host);
    p.dispatchEvent(touch('touchstart', [[100, 100]]));
    p.dispatchEvent(touch('touchmove', [[103, 104]]));
    p.dispatchEvent(touch('touchend', []));
    p.dispatchEvent(touch('touchstart', [[100, 100]]));
    for (let i = 1; i <= 8; i++) p.dispatchEvent(touch('touchmove', [[100 + i * 20, 100 + i * 3]]));
    p.dispatchEvent(touch('touchend', []));
    p.dispatchEvent(touch('touchstart', [[100, 100], [200, 200]]));
    for (let i = 1; i <= 8; i++) p.dispatchEvent(touch('touchmove', [[100, 100 - i * 10], [200, 200 + i * 10]]));
    p.dispatchEvent(touch('touchend', []));
    await tick();
    expect(typed()).toEqual([]);
  });

  it('where the phone may not type (a plain shell without Full terminal), a drag only pans', async () => {
    const sent: string[] = [];
    const t = fakeTransport(sent);
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(TerminalView as never, {
      target: host,
      props: { transport: t.transport, target: { processId: 'p-1', sessionManagerId: null, agent: null }, name: 'sh', scopes: ['observe', 'respond'], onclose: () => {} }
    }) as Record<string, unknown>;
    await vi.waitFor(() => expect(sent).toContain('screen:watch'));
    t.emit('screen:event', { watchId: 'w-1', event: { type: 'snapshot', cols: 80, rows: 24, lines: ['x'], seq: 1, alt: true,
      input: { mouse: 'any', encoding: 'sgr', appCursor: false } } });
    await vi.waitFor(async () => {
      await tick();
      if (!host.querySelector('[data-testid="watch-screen"]')) throw new Error('no screen yet');
    });
    expect(screenOf(host).dataset.drag).toBe('none');
  });
});

async function openCommands(host: HTMLElement) {
  button(host, 'terminal-keys-toggle').click();
  await tick();
  const slash = host.querySelector('[data-testid="terminal-keys-more"] [data-key="slash"]') as HTMLButtonElement;
  expect(slash).not.toBeNull();
  slash.click();
  await vi.waitFor(async () => {
    await tick();
    if (!host.querySelector('[data-testid="terminal-command"]')) throw new Error('no commands yet');
  });
  return host.querySelector('[data-testid="terminal-commands"]') as HTMLElement;
}

describe('the / commands sheet', () => {
  const typed = () => payloads.filter((p) => p.method === 'screen:input').map((p) => atob(String(p.payload.data)));

  it('/ opens the agent’s commands, read on open: common first; a tap types “/name ” and sends nothing', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    const sheet = await openCommands(host);
    expect(payloads.find((p) => p.method === 'screen:commands')?.payload).toMatchObject({ processId: 'p-1' });
    const names = () => Array.from(sheet.querySelectorAll('[data-testid="terminal-command"]')).map((b) => (b as HTMLElement).dataset.name);
    expect(names()).toEqual(['clear', 'compact', 'fix-issue']);

    const filter = sheet.querySelector('[data-testid="terminal-commands-filter"]') as HTMLInputElement;
    filter.value = 'comp';
    filter.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    expect(names()).toEqual(['compact']);

    (sheet.querySelector('[data-name="compact"]') as HTMLButtonElement).click();
    await tick();
    expect(host.querySelector('[data-testid="terminal-commands"]')).toBeNull();
    expect((host.querySelector('textarea') as HTMLTextAreaElement).value).toBe('/compact ');
    expect(sent).not.toContain('msg:send');
    expect(typed()).toEqual([]);
  });

  it('▶ runs a command: it goes to the agent with Enter, like a sent message', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    const sheet = await openCommands(host);
    const run = sheet.querySelectorAll('[data-testid="terminal-command-run"]')[1] as HTMLButtonElement;
    run.click();
    await vi.waitFor(() => expect(payloads.find((p) => p.method === 'msg:send')?.payload).toMatchObject({ processId: 'p-1', text: '/compact' }));
    expect(host.querySelector('[data-testid="terminal-commands"]')).toBeNull();
  });

  it('a program Ctrl+Z stopped offers Resume in place of the keys, until the watch says it runs', async () => {
    const sent: string[] = [];
    const host = await render(sent, { state: 'suspended' });
    expect(host.querySelector('[data-testid="terminal-suspended"]')).not.toBeNull();
    expect(host.querySelector('[data-testid="terminal-keys"]')).toBeNull();
    button(host, 'terminal-resume').click();
    await vi.waitFor(() => expect(payloads.find((p) => p.method === 'screen:resume')?.payload).toMatchObject({ processId: 'p-1' }));
  });

  it('a plain shell has no / key', async () => {
    const sent: string[] = [];
    const t = fakeTransport(sent);
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(TerminalView as never, {
      target: host,
      props: { transport: t.transport, target: { processId: 'p-1', sessionManagerId: null, agent: null }, name: 'sh', scopes: ['observe', 'respond', 'terminal'], onclose: () => {} }
    }) as Record<string, unknown>;
    await vi.waitFor(() => expect(sent).toContain('screen:watch'));
    t.emit('screen:event', { watchId: 'w-1', event: { type: 'snapshot', cols: 80, rows: 24, lines: ['$'], seq: 1 } });
    await vi.waitFor(async () => {
      await tick();
      if (!host.querySelector('[data-testid="watch-screen"]')) throw new Error('no screen yet');
    });
    button(host, 'terminal-keys-toggle').click();
    await tick();
    expect(host.querySelector('[data-key="slash"]')).toBeNull();
    expect(host.querySelector('[data-key="ctrl"]')).not.toBeNull();
  });
});

describe('when, in the header', () => {
  const at = Date.parse('2026-12-21T19:55:00Z');
  const line = (host: HTMLElement) => button(host, 'terminal-when');
  const text = (el: Element) => el.textContent!.replace(/[\u202f\u00a0]/g, ' ');

  beforeEach(() => useFormats({ locale: 'en-IN', timeZone: 'Asia/Kolkata', hourCycle: 'h23', firstDay: 1 }));
  afterEach(() => useFormats(resolveFormats()));

  it('says it in the reader\u2019s zone, and the whole date on a tap', async () => {
    const host = await render([], {}, ['observe'], { when: { said: 'Finished', at }, now: at + 1_200_000 });
    expect(text(line(host))).toBe('Finished 01:25');
    line(host).click();
    await tick();
    expect(text(line(host))).toMatch(/^Finished .*22.*Dec.*2026.*01:25.*(IST|GMT\+5:30)$/);
    line(host).click();
    await tick();
    expect(text(line(host))).toBe('Finished 01:25');
  });

  it('says nothing when no time is known, or once the terminal has ended', async () => {
    expect(line(await render([]))).toBeNull();
    unmount(mounted!);
    mounted = null;
    document.body.innerHTML = '';
    const host = await render([], {}, ['observe'], { when: { said: 'Last output', at }, now: at });
    expect(line(host)).not.toBeNull();
    emit('screen:event', { watchId: 'w-1', event: { type: 'exit', exitCode: 0, seq: 2 } });
    await vi.waitFor(() => expect(line(host)).toBeNull());
  });
});

describe('the phone terminal’s compose box while a line is on its way', () => {
  const box = (host: HTMLElement) => host.querySelector('[data-testid="terminal-compose"]') as HTMLTextAreaElement;
  const write = async (host: HTMLElement, text: string) => {
    box(host).value = text;
    box(host).dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
  };
  const enter = async (host: HTMLElement) => {
    box(host).dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    await tick();
  };
  const lines = (sent: string[]) => sent.filter((m) => m !== 'screen:watch' && m !== 'screen:commands' && m !== 'screen:unwatch');

  it('keeps what was typed since, and a second Enter does not send the line again', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    let answer!: () => void;
    held = new Promise((r) => (answer = r));
    await write(host, 'run the tests');
    await enter(host);
    expect(lines(sent)).toHaveLength(1);
    await enter(host);
    expect(lines(sent)).toHaveLength(1);
    await write(host, 'then open a pull request');
    answer();
    await vi.waitFor(() => expect(button(host, 'terminal-send').disabled).toBe(false));
    expect(box(host).value).toBe('then open a pull request');
  });

  it('is empty once the line it holds was taken', async () => {
    const host = await render([]);
    await write(host, 'run the tests');
    await enter(host);
    await vi.waitFor(() => expect(box(host).value).toBe(''));
  });

  it('“Type anyway” takes the line out of the box once it went in', async () => {
    heldBy = 'win-1';
    const sent: string[] = [];
    const host = await render(sent);
    await write(host, 'run the tests');
    await enter(host);
    await vi.waitFor(() => expect(button(host, 'terminal-type-anyway')?.disabled).toBe(false));
    expect(box(host).value).toBe('run the tests');
    button(host, 'terminal-type-anyway').click();
    await vi.waitFor(() => expect(box(host).value).toBe(''));
    expect(lines(sent)).toHaveLength(2);
  });

  const pick = async (host: HTMLElement, name: string, open?: HTMLElement) => {
    const sheet = open ?? (await openCommands(host));
    (sheet.querySelector(`[data-testid="terminal-command"][data-name="${name}"]`) as HTMLButtonElement).click();
    await tick();
  };

  it('picking a command keeps what was typed, as its arguments, and sends nothing', async () => {
    const sent: string[] = [];
    const host = await render(sent);
    await write(host, 'keep the failing test in mind');
    await pick(host, 'compact');
    expect(box(host).value).toBe('/compact keep the failing test in mind');
    expect(lines(sent)).toEqual([]);
  });

  it('a command picked while the line is on its way stays, and the line goes once it is typed', async () => {
    const host = await render([]);
    let answer!: () => void;
    held = new Promise((r) => (answer = r));
    await write(host, 'run the tests');
    // The `/` key waits while a line is on its way; a list that is already open does not.
    const sheet = await openCommands(host);
    await enter(host);
    await pick(host, 'compact', sheet);
    expect(box(host).value).toBe('/compact run the tests');
    answer();
    await vi.waitFor(() => expect(box(host).value).toBe('/compact '));
  });

  it('a command picked while the line waits for “Type anyway” stays, and the line goes once it is typed', async () => {
    heldBy = 'win-1';
    const host = await render([]);
    await write(host, 'run the tests');
    await enter(host);
    await vi.waitFor(() => expect(button(host, 'terminal-type-anyway')?.disabled).toBe(false));
    await pick(host, 'compact');
    expect(box(host).value).toBe('/compact run the tests');
    button(host, 'terminal-type-anyway').click();
    await vi.waitFor(() => expect(box(host).value).toBe('/compact '));
  });
});
