import { describe, it, expect, vi, beforeEach } from 'vitest';

/**
 * A stored list or map that could not be read is not an empty one: a change made then must not be written over it, and
 * the next look asks for it again. Status-bar commands (statusBar.commands) and the host tree (hostTree.open).
 */
const { mockSend, loads } = vi.hoisted(() => ({
  mockSend: vi.fn(),
  loads: [] as { key: string; end(complete: boolean, value?: string | null): Promise<void> }[]
}));

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));
vi.mock('$lib/stores/ui-prefs', () => ({
  LIST_NOT_LOADED: 'not loaded yet',
  loadUiPrefs: (keys: readonly string[], onValue: (k: string, v: string | null) => void) =>
    new Promise<boolean>((resolve) => {
      loads.push({
        key: keys[0],
        async end(complete, value = null) {
          if (complete) onValue(keys[0], value);
          resolve(complete);
          for (let i = 0; i < 4; i++) await Promise.resolve();
        }
      });
    })
}));

import { statusCommands } from './status-commands.svelte';
import { hostTreeStore } from './host-tree.svelte';

const command = (id: string) => ({ id, label: id, command: 'uptime', host: 'local', intervalSeconds: 30 });
const written = () => mockSend.mock.calls.filter(([t]) => t === 'ui:pref:set').map(([, p]) => JSON.parse(p.value));

beforeEach(() => {
  mockSend.mockClear();
  loads.length = 0;
  statusCommands.resetForTests();
  hostTreeStore.resetForTests();
});

describe('status-bar commands', () => {
  it('a list made without the stored one is refused, before it answered and after it failed', async () => {
    expect(statusCommands.save([command('new')])).toBe('not loaded yet');
    await loads[0].end(false);
    expect(statusCommands.loaded).toBe(false);
    expect(loads).toHaveLength(2);
    expect(statusCommands.save([command('new')])).toBe('not loaded yet');
    expect(written()).toEqual([]);

    await loads[1].end(true, JSON.stringify([command('a')]));
    expect(statusCommands.list.map((c) => c.id)).toEqual(['a']);
    expect(statusCommands.save([...statusCommands.list, command('new')])).toBeNull();
    expect(written().at(-1).map((c: { id: string }) => c.id)).toEqual(['a', 'new']);
  });

  it('whoever waits for the list is told once it really answered', async () => {
    const told = vi.fn();
    void statusCommands.whenLoaded().then(told);
    await loads[0].end(false);
    expect(told).not.toHaveBeenCalled();
    void statusCommands.list;
    await loads[1].end(true, null);
    expect(told).toHaveBeenCalledTimes(1);
  });
});

describe('host tree', () => {
  it('a choice made over a map that could not be read is saved merged into it, once it can', async () => {
    hostTreeStore.set('dock', 'one', true);
    await loads[0].end(false);
    expect(written()).toEqual([]);
    hostTreeStore.set('dock', 'two', false);
    await loads[1].end(true, JSON.stringify({ 'dock:old': true, 'dock:two': true }));
    expect(written().at(-1)).toEqual({ 'dock:old': true, 'dock:one': true, 'dock:two': false });
  });
});
