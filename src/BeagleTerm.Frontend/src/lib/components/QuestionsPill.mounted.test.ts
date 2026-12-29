// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

/** The questions pill over a stand-in store: hidden at zero, the count and the oldest question, opens the queue. */

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { fake } = vi.hoisted(() => ({
  fake: { items: [] as Record<string, unknown>[], notListed: 0, panelOpen: false, show: vi.fn() }
}));
vi.mock('$lib/stores/questions.svelte', () => ({
  questionsStore: () => ({
    get items() { return fake.items; },
    get count() { return fake.items.length; },
    get total() { return fake.items.length + fake.notListed; },
    show: fake.show
  })
}));

vi.mock('$lib/stores/notice-column.svelte', () => ({ noticeColumn: { get isOpen() { return fake.panelOpen; } } }));

const { opened, panes } = vi.hoisted(() => ({ opened: [] as unknown[], panes: new Map<string, { desktopId: string; processId: string }>() }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { locateDaemonProcessPane: (id: string) => panes.get(id) }
}));
const { items, refusal } = vi.hoisted(() => ({ items: [] as unknown[], refusal: { why: null as string | null } }));
vi.mock('$lib/stores/plan-item-open', () => ({ openPlanItem: (i: unknown) => { items.push(i); return refusal.why; } }));
vi.mock('$lib/utils/rail-open', () => ({ openNode: (ref: unknown) => opened.push(ref) }));
vi.mock('$lib/stores/overlay-manager.svelte', () => ({ getOverlayManager: () => undefined }));

import { mount, unmount, flushSync } from 'svelte';
import QuestionsPill from './QuestionsPill.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(QuestionsPill, { target: host });
  flushSync();
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  fake.items = [];
  fake.notListed = 0;
  items.length = 0;
  refusal.why = null;
  fake.panelOpen = false;
  fake.show.mockReset();
  opened.length = 0;
  panes.clear();
});

describe('QuestionsPill', () => {
  it('is not there while nothing asks', () => {
    render();
    expect(host!.querySelector('[data-testid="questions-pill"]')).toBeNull();
  });

  // The one needs-you count (core-state UI Decision 6): the words moved from the old pill into its tooltip.
  it('says how many need you, lists each question in its tooltip, and opens the queue', () => {
    fake.items = [
      { kind: 'request', key: 'a', title: 'Which database?', where: 'Desktop 1', asker: 'plan', since: Date.now() },
      { kind: 'request', key: 'b', title: 'Allow Bash?', where: null, asker: null, since: Date.now() },
      { kind: 'request', key: 'c', title: 'Password for host-b', where: null, asker: null, since: Date.now() }
    ];
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    expect(pill.textContent).toContain('3 need you');
    expect(pill.getAttribute('title')).toContain('Desktop 1 › plan: Which database? · now');
    expect(pill.getAttribute('title')).toContain('Password for host-b');
    expect(host!.querySelector('[role="status"]')?.textContent).toContain('Password for host-b needs you');

    // None of these is asked by a tile shown here: the press opens the queue on it, oldest first.
    pill.click();
    expect(fake.show).toHaveBeenCalledWith('a', pill);
    // The queue is one press away whatever the count's press does.
    const list = host!.querySelector<HTMLButtonElement>('[data-testid="questions-queue-open"]')!;
    list.click();
    expect(fake.show).toHaveBeenLastCalledWith(undefined, list);
  });

  // Decision 6: the count's press cycles focus through the tiles that need the user, oldest first.
  it('goes to the oldest waiting tile, then the next, round and round', () => {
    const t = Date.now();
    const at = (desktopId: string, processId: string) => ({ act: { act: 'go-terminal', ref: { to: 'process', desktopId, processId } } });
    fake.items = [
      { kind: 'thread', key: 'new', title: 'Allow Bash?', since: t, entry: at('d2', 'p2') },
      { kind: 'thread', key: 'old', title: 'Continue? [y/n]', since: t - 60_000, entry: at('d1', 'p1') }
    ] as never;
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    pill.click();
    pill.click();
    pill.click();
    expect(opened).toEqual([
      { to: 'process', desktopId: 'd1', processId: 'p1' },
      { to: 'process', desktopId: 'd2', processId: 'p2' },
      { to: 'process', desktopId: 'd1', processId: 'p1' }
    ]);
    expect(fake.show).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="questions-pill-words"]')).toBeNull();
  });

  // A question card is answered on its card, so that is what a press opens, also when its asker's tile is right here.
  it('opens a question card itself, and shows its words beside the count', () => {
    const LONG = 'Which database should the quarterly reconciliation job read from while the primary is being migrated?';
    panes.set('dp-1', { desktopId: 'd1', processId: 'p1' });
    fake.items = [
      { kind: 'post', key: 'q', title: LONG, since: Date.now(), post: { from: { processId: 'dp-1' } } }
    ] as never;
    render();
    expect(host!.querySelector('[data-testid="questions-pill-words"]')!.textContent).toBe(LONG);
    // The bar cuts it: held over it, it is all there.
    expect(host!.querySelector<HTMLElement>('[data-testid="questions-pill-words"]')!.title).toContain(LONG);
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    pill.click();
    expect(fake.show).toHaveBeenCalledWith('q', pill);
    expect(opened).toEqual([]);
  });

  it('opens the item whose plan asks, and the queue when that cannot be opened', () => {
    const item = { itemId: 'b1', noticeId: null, owner: null };
    fake.items = [{ kind: 'listed', key: 'l', title: 'Keep the old format?', since: Date.now(), item }] as never;
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    expect(pill.getAttribute('aria-label')).toBe('1 needs you. Open the question');
    pill.click();
    expect(items).toEqual([item]);
    expect(fake.show).not.toHaveBeenCalled();
    refusal.why = 'It is not in the backlog any more.';
    pill.click();
    expect(fake.show).toHaveBeenCalledWith('l', pill);
  });

  // The count is the way back to a closed panel: what a press opens is the card whose words stand beside it.
  it.each([
    { panelOpen: false, label: '2 need you. Open the questions', shows: 1, goes: 0 },
    { panelOpen: true, label: '2 need you. Go to the next one waiting', shows: 0, goes: 1 }
  ])('with an older prompt and a card, panel open: $panelOpen', ({ panelOpen, label, shows, goes }) => {
    const t = Date.now();
    fake.panelOpen = panelOpen;
    fake.items = [
      { kind: 'thread', key: 'old', title: 'Continue? [y/n]', since: t - 60_000, entry: { act: { act: 'go-terminal', ref: { to: 'process', desktopId: 'd1', processId: 'p1' } } } },
      { kind: 'post', key: 'card', title: 'Which database?', since: t, post: { from: { processId: 'dp-1' } } }
    ] as never;
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    expect(pill.getAttribute('aria-label')).toBe(label);
    pill.click();
    expect(fake.show).toHaveBeenCalledTimes(shows);
    if (shows) expect(fake.show).toHaveBeenCalledWith('card', pill);
    expect(opened).toHaveLength(goes);
  });

  it('counts those too that a host does not list', () => {
    fake.items = [{ kind: 'request', key: 'a', title: 'Which?', where: null, asker: null, since: Date.now() }];
    fake.notListed = 4;
    render();
    expect(host!.querySelector('[data-testid="questions-pill"]')!.textContent).toContain('5 need you');
  });
});
