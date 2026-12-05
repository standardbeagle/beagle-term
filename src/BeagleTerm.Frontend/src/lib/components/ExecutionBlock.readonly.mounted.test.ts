// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

// The store keeps SvelteMaps: they must be the client build too, or nothing re-renders on a change.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

// The terminal itself drags in xterm, which no unit test may import (AGENTS.md); the header is what
// is under test here, so the children render nothing.
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));
vi.mock('./PaneInterruptionMarker.svelte', () => ({ default: () => {} }));
vi.mock('./ObjectTable.svelte', () => ({ default: () => {} }));
vi.mock('./OutputBlock.svelte', () => ({ default: () => {} }));
vi.mock('./SlotStartAgain.svelte', () => ({ default: () => {} }));
vi.mock('$lib/stores/session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: () => undefined } }));
import { mount, unmount, tick, flushSync } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';
import { readonlyTerminals } from '$lib/stores/readonly-terminals.svelte';
import { READONLY_HINT_MS } from '$lib/utils/readonly-terminal';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(attachSessionId: string) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const execution = {
    id: 'e1', command: 'web', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
    outputs: [{ type: 'pty', command: 'web', args: [], attachSessionId, sessionManagerId: 'sm-1' }]
  };
  mounted = mount(ExecutionBlock, { target: host, props: { execution, isFullscreen: false, fillsPane: true } } as never) as Record<string, unknown>;
}

const badge = () => host?.querySelector('[data-testid="readonly-badge"]') as HTMLElement | null;
const hint = () => host?.querySelector('[data-testid="readonly-hint"]');

beforeEach(() => {
  vi.useFakeTimers();
  readonlyTerminals.reset();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  vi.useRealTimers();
});

describe('a read-only terminal\'s block', () => {
  it('says read-only in its header, then feed ended once the daemon says the feed ended', async () => {
    readonlyTerminals.note('p-web');
    render('p-web');
    await tick();
    expect(badge()?.textContent).toBe('read-only');
    expect(badge()?.dataset.state).toBe('live');

    readonlyTerminals.applyActivity({ processId: 'p-web', readonly: true, ended: true });
    flushSync();
    expect(badge()?.textContent).toBe('feed ended');
    expect(badge()?.dataset.state).toBe('ended');
  });

  it('a refused key shows one brief hint, which goes when the keys stop', async () => {
    readonlyTerminals.note('p-web');
    render('p-web');
    await tick();
    expect(hint()).toBeNull();

    readonlyTerminals.swallowInput('p-web', true);
    readonlyTerminals.swallowInput('p-web', true);
    flushSync();
    expect(host?.querySelectorAll('[data-testid="readonly-hint"]')).toHaveLength(1);
    expect(hint()?.textContent).toContain('Read-only');

    vi.advanceTimersByTime(READONLY_HINT_MS + 1);
    flushSync();
    expect(hint()).toBeNull();
  });

  it('an ordinary terminal shows neither', async () => {
    render('p-shell');
    await tick();
    readonlyTerminals.swallowInput('p-shell', true);
    flushSync();
    expect(badge()).toBeNull();
    expect(hint()).toBeNull();
  });
});
