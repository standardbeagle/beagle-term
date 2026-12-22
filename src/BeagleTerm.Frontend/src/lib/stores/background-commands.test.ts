import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { backgroundCommands } from './background-commands.svelte';

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}
const command = (id: string, more: object = {}) =>
  ({ id, executionId: id, command: 'pytest', sessionId: 'sm-1', startTime: '', isRunning: false, exitCode: 1, wasCancelled: false, outputCount: 0, ...more });
const seen = () => backgroundCommands.commands.map((c) => !!c.seen);

let stop: () => void;
beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  backgroundCommands.reset();
  stop = backgroundCommands.start();
});
afterEach(() => stop());

describe('background commands', () => {
  it('seen is kept with the command by its backend, and shown at once', () => {
    deliver('background:list', { processes: [command('a'), command('b'), command('c', { seen: true })] });
    expect(seen()).toEqual([false, false, true]);
    backgroundCommands.markSeen('a');
    expect(mockSend).toHaveBeenCalledWith('background:markSeen', { processId: 'a' });
    expect(seen()).toEqual([true, false, true]);
    // Another window saw the other one.
    deliver('background:seen', { processId: 'b' });
    expect(seen()).toEqual([true, true, true]);
  });
});
