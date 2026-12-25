// @vitest-environment jsdom
import { afterAll, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

/** The one list of what waits for the user, over the real stores it reads: when the daemons are asked, and what ends a wait. */

// Force Svelte's client build (see QuestionQueueDialog.mounted.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

const { handlers, mockTryRequest } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockTryRequest: vi.fn()
}));
vi.mock('./messages', () => ({
  send: () => {},
  on: (type: string, handler: (payload: unknown) => void) => {
    handlers.set(type, (handlers.get(type) ?? new Set()).add(handler));
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
vi.mock('./rpc', async (orig) => ({
  ...(await orig<typeof import('./rpc')>()),
  tryRequest: (...a: unknown[]) => mockTryRequest(...a)
}));

import { flushSync } from 'svelte';
import { hostLinks } from './host-links.svelte';
import { PLAN_CHANGED_MS } from './plan-source.svelte';
import { processActivity } from './process-activity.svelte';
import { questionsStore } from './questions.svelte';

const emit = (type: string, payload: unknown) => { for (const h of [...(handlers.get(type) ?? [])]) h(payload); };
const asks = () => mockTryRequest.mock.calls.filter(([type]) => type === 'plan:attention').length;
/** The terminals this computer's daemon says are at a prompt. */
let atPrompt: string[] = [];
const answer = () => ({
  hosts: [{
    hostKey: 'local', label: 'This computer', kind: 'local', error: null,
    result: {
      at: 1, daemonInstanceId: 'd1', needsYouTotal: atPrompt.length,
      needsYou: atPrompt.map((id) => ({ kind: 'waiting', title: `${id} asks`, since: 1, owner: { processId: id, name: id } }))
    }
  }]
});
const pass = async (ms: number) => { await vi.advanceTimersByTimeAsync(ms); flushSync(); };

beforeAll(async () => {
  vi.useFakeTimers();
  mockTryRequest.mockImplementation(async (type: string) => ({ ok: true, value: type === 'plan:attention' ? answer() : {} }));
  hostLinks.start();
  questionsStore();
  flushSync();
  await pass(0);
});
afterAll(() => {
  hostLinks.stop();
  vi.useRealTimers();
});
beforeEach(async () => {
  atPrompt = [];
  processActivity.reset();
  await settled();
});

/** Past the ask that a change brings, and answered. */
const settled = () => pass(2 * PLAN_CHANGED_MS);

describe('what waits for the user', () => {
  it('asks again soon after a host has connected, not only at the next poll', async () => {
    const before = asks();
    emit('host:linked', { sessionManagerId: 'host:second', connectionKey: 'second', epoch: 1 });
    await pass(PLAN_CHANGED_MS);
    expect(asks()).toBe(before + 1);
  });

  it('drops a prompt that was answered elsewhere, although the window asks for a secret on that terminal', async () => {
    atPrompt = ['p1'];
    processActivity.apply({ processId: 'p1', state: 'needs-input', evidence: 'Do you want to proceed?' });
    processActivity.hold('p1', 'Asking whether KEY may be used on this host', 'consent-1');
    flushSync();
    await settled();
    expect(questionsStore().total).toBe(1);

    // The daemon's own word, before it is asked again.
    processActivity.apply({ processId: 'p1', state: 'working' });
    flushSync();
    expect(questionsStore().total).toBe(0);
  });
});
