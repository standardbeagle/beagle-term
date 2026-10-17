// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL list; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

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

import { mount, unmount, tick } from 'svelte';
import BackgroundJobList from './BackgroundJobList.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
let counts: Array<[number, number]> = [];

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

const listJobsCalls = () => mockSend.mock.calls.filter(([type]) => type === 'listJobs');

beforeEach(() => {
  handlers.clear();
  mockSend.mockClear();
  counts = [];
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(BackgroundJobList as never, {
    target: host,
    props: {
      expandedSection: null,
      onExpandSection: () => {},
      onCountChange: (running: number, total: number) => counts.push([running, total])
    }
  }) as Record<string, unknown>;
});

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

describe('BackgroundJobList', () => {
  it('asks for nothing before a manager connects', async () => {
    await settle();
    expect(listJobsCalls()).toEqual([]);
  });

  it("lists a manager's jobs when it connects, and only that manager's", async () => {
    deliver('sm:connected', { sessionManagerId: 'sm-1' });
    deliver('sm:connected', { sessionManagerId: 'sm-2' });
    await settle();

    expect(listJobsCalls()).toEqual([
      ['listJobs', { sessionManagerId: 'sm-1' }],
      ['listJobs', { sessionManagerId: 'sm-2' }]
    ]);
  });

  it("replaces one manager's jobs without touching another's", async () => {
    const job = (instanceId: string, sessionManagerId: string, state = 'Running') =>
      ({ id: 1, instanceId, name: instanceId, state, hasMoreData: false, command: 'x', sessionManagerId });
    deliver('job:list', { sessionManagerId: 'sm-1', jobs: [job('a', 'sm-1')] });
    deliver('job:list', { sessionManagerId: 'sm-2', jobs: [job('b', 'sm-2'), job('c', 'sm-2')] });
    deliver('job:list', { sessionManagerId: 'sm-2', jobs: [job('c', 'sm-2', 'Completed')] });
    await settle();

    expect(counts.at(-1)).toEqual([1, 2]);
  });
});
