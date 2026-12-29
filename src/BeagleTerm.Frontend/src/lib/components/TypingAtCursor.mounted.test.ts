// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the real component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});
const say = vi.hoisted(() => ({ take: (_: unknown) => {} }));
vi.mock('$lib/stores/typing-queues.svelte', async () => {
  const { SvelteMap } = await import('svelte/reactivity');
  const aheads = new SvelteMap<string, unknown>();
  say.take = (ahead) => { if (ahead) aheads.set('p1', ahead); else aheads.delete('p1'); };
  return { typingQueues: { viewOf: () => undefined, aheadOf: (id: string) => aheads.get(id) } };
});

import { flushSync, mount, unmount } from 'svelte';
import type { Terminal } from '@xterm/xterm';
import TypingAtCursor from './TypingAtCursor.svelte';

/** A terminal of one line, which draws when it is told to. */
function terminalOf() {
  let line = '$ ';
  const listeners = new Set<() => void>();
  const element = document.createElement('div');
  const screen = element.appendChild(document.createElement('div'));
  screen.className = 'xterm-screen';
  screen.getBoundingClientRect = () => ({ left: 0, top: 0, width: 800, height: 240 }) as DOMRect;
  return {
    terminal: {
      element, rows: 24, cols: 80, options: { fontFamily: 'mono', fontSize: 12 },
      buffer: { active: { baseY: 0, viewportY: 0, cursorY: 0, get cursorX() { return line.length; }, getLine: (row: number) => ({ translateToString: (_: boolean, from = 0, to = 80) => (row ? '' : line).padEnd(80).slice(from, to) }) } },
      onRender: (f: () => void) => { listeners.add(f); return { dispose: () => listeners.delete(f) }; },
      onScroll: () => ({ dispose() {} })
    } as unknown as Terminal,
    draws(next: string) {
      line = next;
      for (const f of [...listeners]) f();
      flushSync();
    }
  };
}

describe('letters drawn ahead of their program', () => {
  let mounted: Record<string, unknown>;
  let t: ReturnType<typeof terminalOf>;
  const allDrawn = vi.fn();
  const drawn = () => document.querySelector('[data-testid="typing-at-cursor"]')?.textContent?.trim() ?? null;
  const at = (col: number, before: string) => ({ row: 0, col, left: 0, cols: 80, rows: 24, before, box: false });
  const ahead = (from: [text: string, before: string][], all = true) => {
    say.take({ from: from.map(([text, before]) => ({ text, at: at(before.length, before) })), all, passing: from.length > 1 });
    flushSync();
  };

  beforeEach(() => {
    allDrawn.mockClear();
    say.take(null);
    t = terminalOf();
    mounted = mount(TypingAtCursor, { target: document.body, props: { processId: 'p1', terminal: t.terminal, wrapper: document.body, onalldrawn: allDrawn } });
    flushSync();
  });
  afterEach(async () => {
    await unmount(mounted);
  });

  it('are there at once, and stay until the terminal has them', () => {
    ahead([['ab', '$ ']]);
    expect(drawn()).toBe('ab');
    expect(allDrawn).toHaveBeenCalled();
    // The word that `a` was shown comes before the output with it.
    ahead([['b', '$ a'], ['ab', '$ ']]);
    expect(drawn()).toBe('ab');
    t.draws('$ a');
    expect(drawn()).toBe('b');
    ahead([['', '$ ab'], ['b', '$ a']]);
    expect(drawn()).toBe('b');
    t.draws('$ ab');
    expect(drawn()).toBeNull();
  });

  it('go at once when they may not be drawn, are taken back, or have lost their place', () => {
    ahead([['ab', '$ ']]);
    say.take(null);
    flushSync();
    expect(drawn()).toBeNull();
    ahead([['a', '$ ']]);
    ahead([['', '$ ']]); // Backspace
    expect(drawn()).toBeNull();
    ahead([['ab', '$ ']]);
    t.draws('something else');
    expect(drawn()).toBeNull();
  });

  it('are not all that was typed while a key that acts is on its way', () => {
    ahead([['ab', '$ ']], false);
    expect(drawn()).toBe('ab');
    expect(allDrawn).not.toHaveBeenCalled();
  });
});
