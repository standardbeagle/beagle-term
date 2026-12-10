import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers } = vi.hoisted(() => ({ handlers: new Map<string, Set<(payload: unknown) => void>>() }));

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  }),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { liveUpgradeStore } from './live-upgrade.svelte';
import { UPGRADED_SETTLE_MS } from '$lib/utils/live-upgrade';

function emit(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

describe('liveUpgradeStore', () => {
  let stop: () => void;
  beforeEach(() => {
    vi.useFakeTimers();
    liveUpgradeStore.reset();
    stop = liveUpgradeStore.initialize();
  });
  afterEach(() => {
    stop();
    liveUpgradeStore.reset();
    vi.useRealTimers();
  });

  it('shows upgrading, then upgraded, then settles back to nothing', () => {
    emit('connection:liveUpgrade', { connectionKey: 'me@box:22', phase: 'upgrading', fromVersion: '1', toVersion: '2' });
    expect(liveUpgradeStore.statusOf('me@box:22')?.phase).toBe('upgrading');
    expect(liveUpgradeStore.statusOf('other')).toBeNull();

    emit('connection:liveUpgrade', { connectionKey: 'me@box:22', phase: 'upgraded', fromVersion: '1', toVersion: '2' });
    expect(liveUpgradeStore.statusOf('me@box:22')?.phase).toBe('upgraded');

    vi.advanceTimersByTime(UPGRADED_SETTLE_MS + 1);
    expect(liveUpgradeStore.statusOf('me@box:22')).toBeNull();
  });

  it('a failure clears the status at once', () => {
    emit('connection:liveUpgrade', { connectionKey: 'local', phase: 'upgrading' });
    emit('connection:liveUpgrade', { connectionKey: 'local', phase: 'failed', detail: 'refused' });
    expect(liveUpgradeStore.statusOf('local')).toBeNull();
  });
});
