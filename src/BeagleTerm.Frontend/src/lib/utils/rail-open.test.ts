import { describe, it, expect, vi, beforeEach } from 'vitest';

const { desktops, requestRevealLatest, revealAskOf } = vi.hoisted(() => ({
  revealAskOf: vi.fn(),
  requestRevealLatest: vi.fn(),
  desktops: [{
    id: 'd1',
    processes: [
      { id: 'ps', type: 'powershell' },
      { id: 'tile', type: 'pty' },
      { id: 'agent', type: 'agent' },
      { id: 'web', type: 'browser' }
    ]
  }]
}));

vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    desktops, setActiveDesktop: vi.fn(), foregroundProcess: vi.fn(),
    getLiveInlinePtySession: (executionId: string) => (executionId === 'e1' ? 'inline-1' : undefined)
  }
}));
vi.mock('$lib/stores/terminal-marks', () => ({ revealAskOf, terminalIdsOf: (p: { id: string }) => [`dp-${p.id}`, `in-${p.id}`] }));
vi.mock('$lib/stores/attention.svelte', () => ({ attentionStore: { clearDesktop: vi.fn() } }));
vi.mock('./reveal-latest', () => ({ requestRevealLatest }));
vi.mock('$lib/stores/code-intel.svelte', () => ({ projectPath: (root: string, path: string) => `${root}/${path}` }));
vi.mock('$lib/stores/widget-panels.svelte', () => ({ widgetPanelStore: { open: vi.fn() } }));

import { openNode } from './rail-open';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { activateSearchHit } from './search-activate';

beforeEach(() => { vi.clearAllMocks(); });

it('comes into sight on the desktop that is already the open one: a planning page over it closes', () => {
  planView.open('overview');
  openNode({ to: 'process', desktopId: 'd1', processId: 'tile' });
  expect(planView.isOpen).toBe(false);
});

describe('openNode reveals a CLI at its latest output', () => {
  it('a shell or a terminal tile: brought forward, then asked to scroll to its bottom', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'ps' });
    expect(desktopStore.foregroundProcess).toHaveBeenCalledWith('d1', 'ps');
    expect(requestRevealLatest).toHaveBeenCalledWith('d1', 'ps', undefined);

    openNode({ to: 'process', desktopId: 'd1', processId: 'tile' });
    expect(requestRevealLatest).toHaveBeenLastCalledWith('d1', 'tile', undefined);
  });

  it('one terminal of a console: its block is what is revealed', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'ps', executionId: 'e1' });
    expect(requestRevealLatest).toHaveBeenLastCalledWith('d1', 'ps', 'e1');
  });

  it('an agent or browser process is not a CLI: no reveal', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'agent' });
    openNode({ to: 'process', desktopId: 'd1', processId: 'web' });
    expect(requestRevealLatest).not.toHaveBeenCalled();
  });

  it('a process no longer on the desktop is neither brought forward nor revealed', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'gone' });
    expect(desktopStore.foregroundProcess).not.toHaveBeenCalled();
    expect(requestRevealLatest).not.toHaveBeenCalled();
  });

  it('chats and tasks keep their behaviour: no reveal', () => {
    openNode({ to: 'chat', desktopId: 'd1', provider: 'claude', slotId: 's', ownerProcessId: 'ps' });
    openNode({ to: 'task', desktopId: 'd1', taskId: 't', ownerProcessId: 'ps' });
    expect(requestRevealLatest).not.toHaveBeenCalled();
  });
});

describe('openNode shows what the terminal asks', () => {
  it('a process: the question of its terminal, or of one inside its transcript', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'tile' });
    expect(revealAskOf).toHaveBeenCalledWith(['dp-tile', 'in-tile']);
  });

  it('one terminal of a console: that one alone', () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'ps', executionId: 'e1' });
    expect(revealAskOf).toHaveBeenCalledWith(['inline-1']);
  });

  it("a card's own way to its terminal, or a process that is gone: nothing opens", () => {
    openNode({ to: 'process', desktopId: 'd1', processId: 'tile' }, undefined, { ask: false });
    openNode({ to: 'process', desktopId: 'd1', processId: 'gone' });
    expect(revealAskOf).not.toHaveBeenCalled();
  });
});

describe('what goes over a planning page', () => {
  it('a found file opens where it can be seen, on the desktop that was in front already too', () => {
    const openEditor = vi.fn();
    planView.open('overview');
    activateSearchHit({ to: 'file', path: 'src/a.ts', line: 3 } as never, { desktopId: 'd1', root: '/w/app', ownerProcessId: null, sessionManagerId: 'sm1' } as never,
      { getOrCreateOverlay: () => ({}), openEditor } as never);
    expect(openEditor).toHaveBeenCalledOnce();
    expect(planView.isOpen).toBe(false);
  });

  it('another desktop takes the page away; the first to arrive, or the same one again, does not', () => {
    planView.open('days');
    planView.noteDesktop(null);
    planView.noteDesktop('d1');
    planView.noteDesktop(null);
    planView.noteDesktop('d1');
    expect(planView.isOpen).toBe(true);
    planView.noteDesktop('d2');
    expect(planView.isOpen).toBe(false);
  });
});
