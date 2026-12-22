import { describe, it, expect, vi, beforeEach } from 'vitest';
import vectors from '../../../../../../tests/fixtures/pane-tabs-vectors.json';

/**
 * Each pane's tab choices are the desktop's layout, kept by its daemon: a window sends each change and the daemon
 * applies it, so two windows never overwrite each other; restore reads the record back
 * (reload-keeps-the-placement). A surface the daemon removes is forgotten everywhere.
 */

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, (p: unknown) => void>() }));
vi.mock('./messages', () => ({
  on: (type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); }
}));
vi.mock('./rpc', () => ({ tryRequest: vi.fn() }));
vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast: vi.fn() } }));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { createPaneTabs, parsePaneTabs, PANE_TABS_KIND, type PaneTabsState } from './pane-tabs.svelte';
import { applyPaneTabsChange, CLI_TAB, processTabKey, surfaceTabKey, type PaneTabGroups, type PaneTabsChange } from '$lib/utils/pane-tabs';

const usage = surfaceTabKey('proc-1', 'usage');
const chart = surfaceTabKey('proc-1', 'chart');

/** The desktop's owner: applies each change to what it holds, as the daemon does, and tells every window. */
function fakeOwner() {
  const held = new Map<string, { seq: number; groups: PaneTabGroups }>();
  const windows: ReturnType<typeof createPaneTabs>[] = [];
  const sent: { desktopId: string; change: PaneTabsChange }[] = [];
  const queue: (() => void)[] = [];
  return {
    held, sent,
    /** Answers the changes waiting, oldest first: announcement to every window, then the sender's reply. */
    async deliver() {
      while (queue.length) queue.shift()!();
      await Promise.resolve();
      await Promise.resolve();
    },
    window() {
      const w = createPaneTabs({
        change: (desktopId, change) => {
          sent.push({ desktopId, change });
          return new Promise<PaneTabsState>((resolve) => queue.push(() => {
            const prior = held.get(desktopId) ?? { seq: 0, groups: {} };
            const next = { seq: prior.seq + 1, groups: applyPaneTabsChange(prior.groups, change) };
            held.set(desktopId, next);
            for (const other of windows) other.announced(desktopId, next);
            resolve(next);
          }));
        }
      });
      windows.push(w);
      return w;
    }
  };
}

let owner: ReturnType<typeof fakeOwner>;
let paneTabs: ReturnType<typeof createPaneTabs>;

beforeEach(() => {
  owner = fakeOwner();
  paneTabs = owner.window();
});

describe('pane tabs store', () => {
  it('a pane with only its CLI records nothing', () => {
    expect(paneTabs.see('d1', 'host', [CLI_TAB])).toBe(CLI_TAB);
    expect(owner.sent).toEqual([]);
  });

  it('a new panel takes the pane at once, and the change is sent to the desktop\'s owner', async () => {
    expect(paneTabs.see('d1', 'host', [CLI_TAB, usage])).toBe(usage);
    expect(owner.sent).toEqual([{ desktopId: 'd1', change: { type: 'see', host: 'host', keys: [CLI_TAB, usage] } }]);
    await owner.deliver();
    expect(owner.held.get('d1')!.groups).toEqual({ host: { active: usage, known: [usage] } });
  });

  it('seeing the same pane again sends nothing', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    expect(owner.sent).toHaveLength(1);
  });

  it('select and cycle move the front; one pane never moves another', () => {
    paneTabs.see('d1', 'a', [CLI_TAB, usage, chart]);
    paneTabs.see('d1', 'b', [CLI_TAB, usage]);
    paneTabs.select('d1', 'a', CLI_TAB);
    expect(paneTabs.active('d1', 'a', [CLI_TAB, usage, chart])).toBe(CLI_TAB);
    expect(paneTabs.active('d1', 'b', [CLI_TAB, usage])).toBe(usage);
    expect(paneTabs.cycle('d1', 'a')).toBe(true);
    expect(paneTabs.active('d1', 'a', [CLI_TAB, usage, chart])).toBe(usage);
    expect(paneTabs.cycle('d1', 'a', -1)).toBe(true);
    expect(paneTabs.active('d1', 'a', [CLI_TAB, usage, chart])).toBe(CLI_TAB);
  });

  it('cycle refuses a pane with nothing but its CLI', () => {
    paneTabs.see('d1', 'host', [CLI_TAB]);
    expect(paneTabs.cycle('d1', 'host')).toBe(false);
    expect(paneTabs.cycle('d1', 'unseen')).toBe(false);
  });

  it('forgetting the last record empties the desktop', async () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    paneTabs.forget('d1', 'host', usage);
    await owner.deliver();
    expect(owner.held.get('d1')!.groups).toEqual({});
    expect(paneTabs.active('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
  });

  it('a surface the daemon removed is forgotten on every desktop', () => {
    paneTabs.see('d1', 'a', [CLI_TAB, usage]);
    paneTabs.see('d2', 'b', [CLI_TAB, usage]);
    expect(handlers.has('surface:removed'), 'subscribed at the first pane drawn').toBe(true);
    handlers.get('surface:removed')!({ id: 'usage', ownerProcessId: 'proc-1' });
    expect(paneTabs.active('d1', 'a', [CLI_TAB, usage])).toBe(CLI_TAB);
    expect(paneTabs.active('d2', 'b', [CLI_TAB, usage])).toBe(CLI_TAB);
    // Posted again, it is a new panel and takes the pane again.
    expect(paneTabs.see('d1', 'a', [CLI_TAB, usage])).toBe(usage);
  });

  it('restore reads the record back without sending it, so a reload keeps the user\'s front', () => {
    paneTabs.restore('d1', [{ kind: PANE_TABS_KIND, payload: { seq: 5, groups: { host: { active: CLI_TAB, known: [usage] } } } }]);
    // The panel arrives after the layout: it is known, so the CLI the user chose stays in front.
    expect(paneTabs.see('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
    expect(owner.sent).toEqual([]);
  });

  it('restore with no record clears the desktop', async () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    await owner.deliver();
    paneTabs.restore('d1', []);
    expect(paneTabs.active('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
  });

  it('a pane whose tab row went away holds no tabs', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    expect(paneTabs.hasTabs('d1', 'host')).toBe(true);
    paneTabs.gone('d1', 'host');
    expect(paneTabs.hasTabs('d1', 'host')).toBe(false);
    expect(paneTabs.tabsOf('d1', 'host')).toEqual([]);
    expect(paneTabs.cycle('d1', 'host')).toBe(false);
  });

  it('parses only readable groups', () => {
    expect(parsePaneTabs({ groups: { a: { active: usage, known: [usage] }, b: 'junk', c: { active: CLI_TAB, known: [] } } }))
      .toEqual({ a: { active: usage, known: [usage] } });
    expect(parsePaneTabs(null)).toEqual({});
  });

  it('a folded process is the pane\'s tab until it leaves', async () => {
    paneTabs.fold('d1', 'host', 'browser-1', { select: true });
    expect(paneTabs.isFolded('d1', 'browser-1')).toBe(true);
    expect(paneTabs.foldedHostOf('d1', 'browser-1')).toBe('host');
    expect(paneTabs.foldedOf('d1', 'host')).toEqual(['browser-1']);
    await owner.deliver();
    expect(owner.held.get('d1')!.groups).toEqual(
      { host: { active: processTabKey('browser-1'), known: [processTabKey('browser-1')], procs: ['browser-1'] } });
    // One group at a time: folded into another pane, it leaves the first.
    paneTabs.fold('d1', 'other', 'browser-1', { select: false });
    expect(paneTabs.foldedOf('d1', 'host')).toEqual([]);
    expect(paneTabs.foldedHostOf('d1', 'browser-1')).toBe('other');
    expect(paneTabs.unfold('d1', 'browser-1')).toBe('other');
    expect(paneTabs.isFolded('d1', 'browser-1')).toBe(false);
  });

  it('a process that leaves the desktop leaves its group; a host that leaves takes its record', () => {
    paneTabs.fold('d1', 'host', 'browser-1', { select: true });
    paneTabs.fold('d1', 'host', 'viewer-1', { select: false });
    paneTabs.processLeft('d1', 'browser-1');
    expect(paneTabs.foldedOf('d1', 'host')).toEqual(['viewer-1']);
    paneTabs.processLeft('d1', 'host');
    expect(paneTabs.isFolded('d1', 'viewer-1')).toBe(false);
  });

  it('restores folded processes with the group', () => {
    paneTabs.restore('d1', [{ kind: PANE_TABS_KIND, payload: { seq: 1, groups: { host: { active: CLI_TAB, known: [], procs: ['viewer-1'] } } } }]);
    expect(paneTabs.foldedHostOf('d1', 'viewer-1')).toBe('host');
  });
});

describe('pane tabs in two windows', () => {
  it('what each window folds is kept, and both show both', async () => {
    const a = owner.window(), b = owner.window();
    a.fold('d1', 'host', 'browser-1', { select: false });
    b.fold('d1', 'host', 'viewer-1', { select: false });
    await owner.deliver();
    for (const w of [a, b]) expect(w.foldedOf('d1', 'host')).toEqual(['browser-1', 'viewer-1']);
  });

  it('a tab chosen in one window is chosen in the other', async () => {
    const a = owner.window(), b = owner.window();
    a.see('d1', 'host', [CLI_TAB, usage]);
    await owner.deliver();
    b.select('d1', 'host', CLI_TAB);
    await owner.deliver();
    expect(a.active('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
  });

  it('a window whose own change is unanswered keeps showing it, then both agree', async () => {
    const a = owner.window(), b = owner.window();
    a.see('d1', 'host', [CLI_TAB, usage, chart]);
    await owner.deliver();
    a.select('d1', 'host', CLI_TAB);
    b.select('d1', 'host', usage);
    a.select('d1', 'host', chart);
    a.announced('d1', { seq: 2, groups: { host: { active: CLI_TAB, known: [usage, chart] } } });
    expect(a.active('d1', 'host', [CLI_TAB, usage, chart])).toBe(chart);
    await owner.deliver();
    for (const w of [a, b]) expect(w.active('d1', 'host', [CLI_TAB, usage, chart])).toBe(chart);
  });

  it('an older answer never overwrites a newer one', () => {
    const a = owner.window();
    a.announced('d1', { seq: 9, groups: { host: { active: usage, known: [usage] } } });
    a.announced('d1', { seq: 8, groups: {} });
    expect(a.active('d1', 'host', [CLI_TAB, usage])).toBe(usage);
  });
});

describe('the rules the daemon shares (tests/fixtures/pane-tabs-vectors.json)', () => {
  it.each(vectors.cases)('$name', ({ before, change, after }) => {
    expect(applyPaneTabsChange(before as PaneTabGroups, change as PaneTabsChange)).toEqual(after);
  });
});
