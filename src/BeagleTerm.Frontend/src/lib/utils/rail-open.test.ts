import { describe, it, expect, vi, beforeEach } from 'vitest';

const { desktops, requestRevealLatest } = vi.hoisted(() => ({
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
  desktopStore: { desktops, setActiveDesktop: vi.fn(), foregroundProcess: vi.fn() }
}));
vi.mock('$lib/stores/attention.svelte', () => ({ attentionStore: { clearDesktop: vi.fn() } }));
vi.mock('./reveal-latest', () => ({ requestRevealLatest }));

import { openNode } from './rail-open';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { planView } from '$lib/stores/plan-view.svelte';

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
