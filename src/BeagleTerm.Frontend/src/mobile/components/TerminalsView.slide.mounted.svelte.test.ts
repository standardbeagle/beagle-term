// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL list; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick, flushSync } from 'svelte';
import { watchSlides } from '../../test-setup/row-slides';
import type { TerminalActivity } from '../inbox-model';
import type { MobileInboxStore } from '../mobile-inbox.svelte';
import { toCard, type HostGroup } from '../terminals-model';
import TerminalsView from './TerminalsView.svelte';

/**
 * The phone's cards are new arrays with every word a terminal says. A card that gained a line pushes those under it
 * down: they are laid out anew, they did not move.
 */
const NOW = Date.parse('2026-12-07T12:00:00Z');

/** Most recent first is the order drawn: `ago` is how long since it last said something. */
function terminal(processId: string, ago: number, state: TerminalActivity['state'] = 'idle') {
  return toCard({
    processId, sessionManagerId: 'sm-1', hostKey: 'local', via: null, state, background: false, evidence: null,
    title: processId, agent: null, lastOutputAt: NOW - ago, outcome: null, since: NOW - 60_000, project: null
  }, NOW, true);
}

function hosts(...cards: ReturnType<typeof terminal>[]): HostGroup[] {
  return [{
    hostKey: 'local', via: null, reachable: true,
    projects: [{ id: 'local|p', key: 'p', name: 'p', hostKey: 'local', via: null, cards, waiting: 0 }]
  }];
}

let host: HTMLElement;
let mounted: Record<string, unknown>;
let slides: ReturnType<typeof watchSlides>;
let store: { terminals: HostGroup[] };

const idOf = (slot: HTMLElement) => slot.querySelector<HTMLElement>('[data-process-id]')!.dataset.processId!;
const drawn = () => [...host.querySelectorAll<HTMLElement>('.slot')].map(idOf);

async function show(...cards: ReturnType<typeof terminal>[]) {
  store.terminals = hosts(...cards);
  flushSync();
  await tick();
  await tick();
}

beforeEach(async () => {
  vi.spyOn(Date, 'now').mockReturnValue(NOW);
  localStorage.clear();
  const state = $state({
    terminals: hosts(terminal('a', 1), terminal('b', 2), terminal('c', 3)),
    consolePrompts: [], listed: true, now: NOW,
    run: { busy: false, ready: false, returned: null },
    look: () => undefined,
    preview: () => undefined,
    open: vi.fn(), showMessages: vi.fn(), newTerminal: vi.fn()
  });
  store = state;
  host = document.createElement('div');
  document.body.appendChild(host);
  slides = watchSlides('.slot', idOf, (slot) => (slot.textContent!.includes('two lines') ? 40 : 20));
  mounted = mount(TerminalsView, { target: host, props: { store: state as unknown as MobileInboxStore } }) as Record<string, unknown>;
  flushSync();
  await tick();
  slides.clear();
});

afterEach(() => {
  void unmount(mounted);
  host.remove();
  slides.restore();
  vi.restoreAllMocks();
});

/** The same terminal with a longer thing to say: its card is taller. */
const grown = (card: ReturnType<typeof terminal>) => ({ ...card, line: 'now two lines' });

describe('TerminalsView: what slides', () => {
  it('nothing, when a card grew and the order is the same', async () => {
    await show(grown(terminal('a', 1)), terminal('b', 2), terminal('c', 3));
    expect(host.querySelector('.slot')!.textContent).toContain('two lines');
    expect(drawn()).toEqual(['a', 'b', 'c']);
    expect(slides.slid).toEqual({});
  });

  it('every card whose place changed with the order, at its own size', async () => {
    vi.mocked(Date.now).mockReturnValue(NOW + 60_000); // past the least time between two sorts
    await show(terminal('a', 2), terminal('b', 3), terminal('c', 1));
    expect(drawn()).toEqual(['c', 'a', 'b']);
    expect(Object.keys(slides.slid).sort()).toEqual(['a', 'b', 'c']);
    for (const frames of Object.values(slides.slid)) expect(frames).not.toContain('scale');
  });

  it('only in the section that changed: a card that grew under another heading slides nothing there', async () => {
    await show(terminal('w', 1, 'working'), terminal('a', 1), terminal('b', 2), terminal('c', 3));
    slides.clear();
    // A second working card, while an idle one grows: the idle ones keep their order.
    await show(terminal('w', 2, 'working'), terminal('v', 1, 'working'), grown(terminal('a', 1)), terminal('b', 2), terminal('c', 3));
    expect(drawn()).toEqual(['v', 'w', 'a', 'b', 'c']);
    expect(Object.keys(slides.slid)).toEqual(['w']);
  });
});
