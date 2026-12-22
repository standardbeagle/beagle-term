import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * Each pane's tab choices are the desktop's layout, kept by its daemon as one attachment (kind `pane-tabs`):
 * written on every change, forgotten when back to the defaults, read back on restore
 * (reload-keeps-the-placement). A surface the daemon removes is forgotten everywhere.
 */

const { mockSend, handlers } = vi.hoisted(() => ({
  mockSend: vi.fn(),
  handlers: new Map<string, (p: unknown) => void>()
}));
vi.mock('./messages', () => ({
  send: (...a: unknown[]) => mockSend(...a),
  on: (type: string, h: (p: unknown) => void) => { handlers.set(type, h); return () => handlers.delete(type); }
}));
vi.mock('svelte', async () => {
  const actual = await vi.importActual<typeof import('svelte')>('svelte');
  return { ...actual, flushSync: (fn?: () => void) => fn?.() };
});

import { paneTabs, parsePaneTabs, PANE_TABS_KIND } from './pane-tabs.svelte';
import { CLI_TAB, processTabKey, surfaceTabKey } from '$lib/utils/pane-tabs';

const usage = surfaceTabKey('proc-1', 'usage');
const chart = surfaceTabKey('proc-1', 'chart');

beforeEach(() => {
  paneTabs.reset();
  mockSend.mockClear();
});

describe('pane tabs store', () => {
  it('a pane with only its CLI records nothing', () => {
    expect(paneTabs.see('d1', 'host', [CLI_TAB])).toBe(CLI_TAB);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('a new panel takes the pane and is recorded as the desktop attachment', () => {
    expect(paneTabs.see('d1', 'host', [CLI_TAB, usage])).toBe(usage);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:recordAttachment', {
      desktopId: 'd1', id: 'pane-tabs:d1', kind: PANE_TABS_KIND,
      payload: { groups: { host: { active: usage, known: [usage] } } }
    });
  });

  it('seeing the same pane again writes nothing', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    mockSend.mockClear();
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    expect(mockSend).not.toHaveBeenCalled();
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

  it('forgetting the last record forgets the attachment', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    paneTabs.forget('d1', 'host', usage);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: 'pane-tabs:d1' });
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

  it('restore reads the record back without writing it, so a reload keeps the user\'s front', () => {
    paneTabs.restore('d1', [{ kind: PANE_TABS_KIND, payload: { groups: { host: { active: CLI_TAB, known: [usage] } } } }]);
    expect(mockSend).not.toHaveBeenCalled();
    // The panel arrives after the layout: it is known, so the CLI the user chose stays in front.
    expect(paneTabs.see('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
    expect(mockSend).not.toHaveBeenCalled();
  });

  it('restore with no record clears the desktop', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    paneTabs.restore('d1', []);
    expect(paneTabs.active('d1', 'host', [CLI_TAB, usage])).toBe(CLI_TAB);
  });

  it('forgetHost drops a pane that left for good', () => {
    paneTabs.see('d1', 'host', [CLI_TAB, usage]);
    paneTabs.forgetHost('d1', 'host');
    expect(paneTabs.tabsOf('d1', 'host')).toEqual([]);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:forgetAttachment', { id: 'pane-tabs:d1' });
  });

  it('parses only readable groups', () => {
    expect(parsePaneTabs({ groups: { a: { active: usage, known: [usage] }, b: 'junk', c: { active: CLI_TAB, known: [] } } }))
      .toEqual({ a: { active: usage, known: [usage] } });
    expect(parsePaneTabs(null)).toEqual({});
  });

  it('a folded process is the pane\'s tab, recorded with the group, until it leaves', () => {
    paneTabs.fold('d1', 'host', 'browser-1', { select: true });
    expect(paneTabs.isFolded('d1', 'browser-1')).toBe(true);
    expect(paneTabs.foldedHostOf('d1', 'browser-1')).toBe('host');
    expect(paneTabs.foldedOf('d1', 'host')).toEqual(['browser-1']);
    expect(mockSend).toHaveBeenLastCalledWith('desktop:recordAttachment', {
      desktopId: 'd1', id: 'pane-tabs:d1', kind: PANE_TABS_KIND,
      payload: { groups: { host: { active: processTabKey('browser-1'), known: [processTabKey('browser-1')], procs: ['browser-1'] } } }
    });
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
    paneTabs.restore('d1', [{ kind: PANE_TABS_KIND, payload: { groups: { host: { active: CLI_TAB, known: [], procs: ['viewer-1'] } } } }]);
    expect(paneTabs.foldedHostOf('d1', 'viewer-1')).toBe('host');
  });
});

