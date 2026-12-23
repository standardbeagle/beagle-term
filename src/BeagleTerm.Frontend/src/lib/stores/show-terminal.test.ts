import { describe, it, expect, vi, beforeEach } from 'vitest';

const { d, u, sms } = vi.hoisted(() => ({
  d: {
    activeDesktopId: 'd1', desktops: [{ id: 'd1', name: 'Desktop 1' }],
    panes: new Map<string, { desktopId: string; processId: string; executionId?: string }>(),
    detached: new Map<string, { desktopId: string; name: string }>(),
    calls: [] as string[], adopts: true
  },
  u: { hosts: [] as unknown[], afterRefresh: null as unknown[] | null },
  sms: new Map<string, unknown>()
}));

vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    get activeDesktopId() { return d.activeDesktopId; },
    get desktops() { return d.desktops; },
    locateDaemonProcessPane: (id: string) => d.panes.get(id),
    locateDaemonProcess: (id: string) => (d.panes.has(id) ? { desktopName: 'Desktop 1' } : undefined),
    detachedDesktopShowing: (id: string) => d.detached.get(id),
    setActiveDesktop: (id: string) => d.calls.push(`active ${id}`),
    foregroundProcess: (id: string, p: string) => d.calls.push(`front ${id}/${p}`),
    reattachDesktop: (id: string, onShown?: () => void) => {
      d.calls.push(`reattach ${id}`);
      for (const [pid, away] of d.detached) if (away.desktopId === id) d.panes.set(pid, { desktopId: id, processId: `pane-${pid}` });
      onShown?.();
    },
    showTerminalInline: () => false,
    adoptTerminal: (id: string, t: { processId: string }) => {
      if (!d.adopts) return false;
      d.calls.push(`adopt ${id}/${t.processId}`);
      d.panes.set(t.processId, { desktopId: id, processId: `pane-${t.processId}` });
      return true;
    }
  }
}));
vi.mock('./unplaced.svelte', () => ({
  unplacedStore: {
    get hosts() { return u.hosts; },
    forget: (id: string) => d.calls.push(`forget ${id}`),
    refresh: async () => { if (u.afterRefresh) u.hosts = u.afterRefresh; }
  }
}));
vi.mock('./center-focus.svelte', () => ({ centerFocus: {
  request: (id: string, o: { executionId?: string } = {}) => d.calls.push(`focus ${id}${o.executionId ? `/${o.executionId}` : ''}`)
} }));
vi.mock('$lib/utils/reveal-latest', () => ({
  requestRevealLatest: (id: string, pid: string, ex?: string) => d.calls.push(`reveal ${id}/${pid}/${ex}`)
}));
vi.mock('./readonly-terminals.svelte', () => ({ readonlyTerminals: { note: vi.fn() } }));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { getSessionManager: (id: string) => sms.get(id) } }));

import { pressShowTerminal, shownOn, showTerminal, wouldPlaceOn } from './show-terminal';

const listed = (uri: string | null, processId = 'p1') => [{
  key: uri ? 'ssh:box' : 'local', label: uri ? 'box' : 'This computer', uri,
  processes: [{ processId, sessionManagerId: 'sm1', command: 'claude' }]
}];

beforeEach(() => {
  d.panes.clear();
  d.detached.clear();
  d.calls.length = 0;
  d.adopts = true;
  u.hosts = [];
  u.afterRefresh = null;
  sms.clear();
});

describe('showing a terminal', () => {
  it('goes to the pane that already shows it', () => {
    d.panes.set('p1', { desktopId: 'd2', processId: 'x' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['active d2', 'front d2/x', 'focus d2']);
    expect(shownOn('p1')).toBe('Desktop 1');
    expect(wouldPlaceOn('p1')).toBeNull();
  });

  it('names the block of a console that shows several, so the answer cannot reach another terminal', () => {
    d.panes.set('p1', { desktopId: 'd2', processId: 'x', executionId: 'ex1' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['active d2', 'front d2/x', 'reveal d2/x/ex1', 'focus d2/ex1']);
  });

  it('puts one that is on no desktop on the desktop in front', () => {
    u.hosts = listed(null);
    expect(wouldPlaceOn('p1')).toBe('Desktop 1');
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['adopt d1/p1', 'forget p1', 'active d1', 'front d1/pane-p1', 'focus d1']);
  });

  it('brings a closed desktop back, then its pane to the front', () => {
    d.detached.set('p1', { desktopId: 'd9', name: 'Old' });
    expect(showTerminal('p1')).toBe(true);
    expect(d.calls).toEqual(['reattach d9', 'active d9', 'front d9/pane-p1', 'focus d9']);
  });

  it('asks the hosts once more for a terminal it has not heard of', async () => {
    u.afterRefresh = listed(null);
    expect(await pressShowTerminal('p1', () => showTerminal('p1'))).toBeNull();
    expect(d.calls).toContain('adopt d1/p1');
  });

  it('never places another host\'s terminal through this computer: it says which host to open', async () => {
    u.hosts = listed('workspace://u@box:22');
    expect(await pressShowTerminal('p1', () => showTerminal('p1'))).toMatch(/no session open on box/);
    expect(d.calls).toEqual([]);
    sms.set('sm1', { connectionKind: 'ssh', connectionUri: 'workspace://u@box:22' });
    expect(showTerminal('p1')).toBe(true);
  });

  it('says so when it is nowhere to be found, or could not be drawn', async () => {
    expect(await pressShowTerminal('p1', () => showTerminal('p1'))).toMatch(/no desktop open/);
    u.hosts = listed(null);
    d.adopts = false;
    expect(showTerminal('p1')).toBe(false);
    expect(d.calls).toEqual([]);
  });
});
