// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL page; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import StartPage from './StartPage.svelte';
import ConnectionAutocomplete from './ConnectionAutocomplete.svelte';
import type { StartEntry, StartFound } from '$lib/utils/start-found';

let host: HTMLElement;
let mounted: Record<string, any> | null = null;

function show(component: unknown, props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component as never, { target: host, props }) as Record<string, any>;
}

async function settle() {
  for (let i = 0; i < 6; i++) { await tick(); await Promise.resolve(); }
}

const asked = () => mockSend.mock.calls.filter((c) => c[0] === 'start:found').map((c) => c[1]);

async function answer(payload: object, type = 'start:found:result') {
  const correlationId = asked().at(-1).correlationId;
  for (const h of [...(handlers.get(type) ?? [])]) h({ correlationId, ...payload });
  await settle();
}

const row = (source: string, name: string, over: Partial<StartEntry> = {}): StartEntry => ({ id: `${source}:${name}`, source, name, ...over });
const look = (over: Partial<StartFound>): StartFound => ({ runId: 'r1', revision: 1, settled: false, complete: false, sources: [], entries: [], ...over });
const names = () => [...host.querySelectorAll('.start-entry .name')].map((n) => n.textContent);
const focused = () => document.activeElement?.querySelector('.name')?.textContent ?? document.activeElement?.className;
async function key(name: string, over: KeyboardEventInit = {}) {
  document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: name, bubbles: true, cancelable: true, ...over }));
  await settle();
}

beforeEach(() => vi.useFakeTimers());
afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  host?.remove();
  handlers.clear();
  mockSend.mockReset();
  vi.useRealTimers();
});

describe('the start page', () => {
  it('follows the look: asks for its next change until nothing more can change', async () => {
    show(StartPage, { onTake: vi.fn(), onLeave: vi.fn() });
    await settle();
    expect(host.querySelector('h2')?.textContent).toBe('Your terminal is ready');
    expect(asked()).toHaveLength(1);
    expect(asked()[0].runId).toBeUndefined();
    await answer(look({ revision: 3, sources: [{ id: 'wsl', state: 'pending' }], entries: [row('agents', 'Claude')] }));
    expect(names()).toEqual(['Claude']);
    expect(host.textContent).toContain('Checking WSL...');
    expect(asked().at(-1)).toMatchObject({ runId: 'r1', after: 3 });
    await answer(look({ revision: 4, settled: true, complete: true, sources: [{ id: 'wsl', state: 'found' }], entries: [row('agents', 'Claude'), row('wsl', 'Ubuntu')] }));
    expect(names()).toEqual(['Claude', 'Ubuntu']);
    expect(asked()).toHaveLength(2);
  });

  it('starts a new look when the old one is no longer kept, and leaves the rows until the new ones stand', async () => {
    show(StartPage, { onTake: vi.fn(), onLeave: vi.fn() });
    await settle();
    await answer(look({ settled: true, entries: [row('powershell', 'a'), row('ssh', 'b')] }));
    mounted!.enter();
    await answer({ gone: true });
    expect(asked()).toHaveLength(3);
    expect(asked()[2].runId).toBeUndefined();
    expect(names()).toEqual(['a', 'b']);
    await answer(look({ runId: 'r2' }));
    expect(asked()[3]).toMatchObject({ runId: 'r2', after: 1 });
    expect(names()).toEqual(['a', 'b']);
    await answer(look({ runId: 'r2', revision: 2, settled: true, complete: true, entries: [row('powershell', 'a'), row('ssh', 'c')] }));
    expect(names()).toEqual(['a', 'c']);
    expect(focused()).toBe('a');
  });

  it('does not start looks without end when none is kept', async () => {
    show(StartPage, { onTake: vi.fn(), onLeave: vi.fn() });
    await settle();
    await answer(look({ settled: true, entries: [row('powershell', 'a')] }));
    for (let i = 0; i < 5; i++) {
      await answer({ gone: true });
      if (i < 4) {
        await vi.advanceTimersByTimeAsync(2000);
        await settle();
        await answer(look({ runId: `again${i}` }));
      }
    }
    const count = asked().length;
    await vi.advanceTimersByTimeAsync(60_000);
    expect(asked()).toHaveLength(count);
    expect(host.querySelector('[data-testid="start-error"]')!.textContent).toContain('This check is no longer available. Start a new one.');
    expect(names()).toEqual(['a']);
  });

  it('asks again while the session server starts, then says why there is no list, with a Retry', async () => {
    const onLeave = vi.fn();
    show(StartPage, { onTake: vi.fn(), onLeave });
    await settle();
    for (let i = 0; i < 5; i++) {
      await answer({ error: 'not running yet' }, 'start:found:error');
      await vi.advanceTimersByTimeAsync(2000);
      await settle();
    }
    expect(asked()).toHaveLength(5);
    const error = host.querySelector('[data-testid="start-error"]')!;
    expect(error.textContent).toContain('not running yet');
    (error.querySelector('button') as HTMLButtonElement).click();
    await settle();
    expect(asked()).toHaveLength(6);
    expect(onLeave).toHaveBeenCalledOnce();
    expect(host.querySelector('[data-testid="start-error"]')).toBeNull();
  });

  it('retries the one source that did not answer, and gives the keyboard back', async () => {
    const onLeave = vi.fn();
    show(StartPage, { onTake: vi.fn(), onLeave });
    await settle();
    await answer(look({ settled: true, complete: true, sources: [{ id: 'wsl', state: 'timedOut' }], entries: [row('agents', 'Claude')] }));
    (host.querySelector('[data-source="wsl"] button') as HTMLButtonElement).click();
    await settle();
    expect(asked().at(-1)).toMatchObject({ runId: 'r1', retry: 'wsl' });
    expect(onLeave).toHaveBeenCalled();
    expect(names()).toEqual(['Claude']);
  });

  it('never takes the keyboard by itself; entered, the arrows, digits and Esc work', async () => {
    const onTake = vi.fn();
    const onLeave = vi.fn();
    show(StartPage, { onTake, onLeave });
    await settle();
    expect(mounted!.enter()).toBe(false);
    await answer(look({ settled: true, complete: true, entries: [row('powershell', 'a'), row('wsl', 'b'), row('ssh', 'c')] }));
    expect(host.contains(document.activeElement)).toBe(false);
    expect(mounted!.enter()).toBe(true);
    expect(focused()).toBe('a');
    await key('ArrowDown'); expect(focused()).toBe('b');
    await key('End'); expect(focused()).toBe('c');
    await key('ArrowDown'); expect(focused()).toBe('c');
    await key('2'); expect(focused()).toBe('b');
    await key('Home'); await key('ArrowUp'); expect(focused()).toBe('a');
    expect(host.querySelectorAll('.start-entry[tabindex="0"]')).toHaveLength(1);
    (document.activeElement as HTMLButtonElement).click();
    expect(onTake.mock.calls[0][0].name).toBe('a');
    await key('Escape');
    expect(onLeave).toHaveBeenCalled();
  });

  it('keeps the row the keyboard is on when a late one joins', async () => {
    show(StartPage, { onTake: vi.fn(), onLeave: vi.fn() });
    await settle();
    await answer(look({ settled: true, entries: [row('powershell', 'a'), row('ssh', 'c')] }));
    mounted!.enter();
    await key('ArrowDown');
    await answer(look({ revision: 2, settled: true, complete: true, entries: [row('powershell', 'a'), row('ssh', 'c'), row('wsl', 'late')] }));
    expect(names()).toEqual(['a', 'c', 'late']);
    expect(focused()).toBe('c');
  });
});

describe('a desktop with no terminal yet', () => {
  function open() {
    const props = { onSelectConnection: vi.fn(), onRunCommand: vi.fn(), onClose: vi.fn() };
    show(ConnectionAutocomplete, { mode: 'empty-desktop', ...props });
    return props;
  }
  const input = () => host.querySelector('.autocomplete-input') as HTMLInputElement;
  async function connections() {
    const { correlationId } = mockSend.mock.calls.find((c) => c[0] === 'connections:list')![1];
    for (const h of [...(handlers.get('connections:list:result') ?? [])])
      h({ correlationId, connections: [{ kind: 'local', name: 'Local PowerShell' }, { kind: 'workspace', name: 'build', uri: 'workspace://build' }] });
    await settle();
  }

  it('shows the page with the bar focused; Enter with nothing typed connects to nothing', async () => {
    const props = open();
    await settle();
    await connections();
    expect(host.querySelector('h2')?.textContent).toBe('Start a terminal');
    expect(document.activeElement).toBe(input());
    expect(host.querySelector('.autocomplete-item')).toBeNull();
    await key('Enter');
    expect(props.onSelectConnection).not.toHaveBeenCalled();
    expect(props.onRunCommand).not.toHaveBeenCalled();
  });

  it('opens the connections with the down arrow; Enter takes one and Esc closes the list, not the desktop', async () => {
    const props = open();
    await settle();
    await connections();
    await key('ArrowDown');
    expect([...host.querySelectorAll('.item-name')].map((n) => n.textContent)).toEqual(['Local PowerShell', 'build']);
    await key('Escape');
    expect(host.querySelector('.autocomplete-item')).toBeNull();
    expect(props.onClose).not.toHaveBeenCalled();
    await key('ArrowDown');
    await key('ArrowDown');
    await key('Enter');
    expect(props.onSelectConnection.mock.calls[0][0].name).toBe('build');
  });

  it('runs what is typed, before anything was found', async () => {
    const props = open();
    await settle();
    input().value = 'Get-Date';
    input().dispatchEvent(new Event('input', { bubbles: true }));
    await settle();
    await key('Enter');
    expect(props.onRunCommand).toHaveBeenCalledWith('Get-Date');
  });

  it('lets Tab go on from a bar it came to, so nothing after the bar is out of reach', async () => {
    open();
    await settle();
    await answer(look({ settled: true, complete: true, entries: [row('agents', 'Claude', { command: 'claude' })] }));
    /** A Tab nobody took is the browser's to move with; here the test moves for it. */
    const tab = async (shiftKey = false) => {
      const event = new KeyboardEvent('keydown', { key: 'Tab', shiftKey, bubbles: true, cancelable: true });
      document.activeElement!.dispatchEvent(event);
      await settle();
      return event.defaultPrevented;
    };
    expect(await tab()).toBe(true);
    expect(focused()).toBe('Claude');
    expect(await tab()).toBe(false);
    input().focus();
    expect(await tab()).toBe(false);
    input().focus();
    expect(await tab(true)).toBe(false);
    // Esc is not Tab: from the bar it leads to, Tab goes to the page again.
    (host.querySelector('.start-entry') as HTMLElement).focus();
    await key('Escape');
    expect(document.activeElement).toBe(input());
    expect(await tab()).toBe(true);
    expect(focused()).toBe('Claude');
  });

  it('Tab goes to the found list; a computer there is connected to, a program is run', async () => {
    const props = open();
    await settle();
    await answer(look({ settled: true, complete: true, entries: [row('ssh', 'build', { uri: 'workspace://build' }), row('agents', 'Claude', { command: 'claude' })] }));
    await key('Tab');
    expect(focused()).toBe('build');
    (document.activeElement as HTMLButtonElement).click();
    expect(props.onSelectConnection).toHaveBeenCalledWith({ kind: 'workspace', name: 'build', uri: 'workspace://build' });
    await key('ArrowDown');
    (document.activeElement as HTMLButtonElement).click();
    expect(props.onRunCommand).toHaveBeenCalledWith('claude');
    await key('Escape');
    expect(document.activeElement).toBe(input());
  });
});
