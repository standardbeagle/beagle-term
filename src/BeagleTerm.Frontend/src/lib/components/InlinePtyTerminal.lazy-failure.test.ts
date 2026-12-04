// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';

// What InlinePtyTerminal does when the emulator chunk cannot be fetched. Its own file: the chunk
// is fetched once per module graph, and InlinePtyTerminal.lazy.test.ts needs it to land.

// Mounts the REAL terminal block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick } from 'svelte';

// The bus is stubbed; the process store is real.
const { handlers, mockSend } = vi.hoisted(() => {
  return {
    handlers: new Map<string, Set<(payload: unknown) => void>>(),
    mockSend: vi.fn()
  };
});

vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  getConnectionStatus: () => 'connected',
  discardQueued: () => {}
}));

// What a chunk that cannot be fetched looks like to the caller.
vi.mock('../terminal/xterm', () => {
  throw new Error('Failed to fetch dynamically imported module');
});

import InlinePtyTerminal from './InlinePtyTerminal.svelte';
import { processStore } from '$lib/stores/process.svelte';

let host: HTMLElement | null = null;
let instance: Record<string, unknown> | null = null;

beforeAll(() => {
  processStore.initialize();
  vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockReturnValue(
    { x: 0, y: 0, top: 0, left: 0, right: 808, bottom: 300, width: 808, height: 300, toJSON: () => ({}) } as DOMRect
  );
});

afterEach(async () => {
  if (instance) { await unmount(instance); instance = null; }
  host?.remove();
  host = null;
  mockSend.mockClear();
});

function mountBlock(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  instance = mount(InlinePtyTerminal as never, {
    target: host,
    props: { sessionManagerId: 'sm-1', command: 'htop', ...props }
  }) as Record<string, unknown>;
  return host;
}

function sent(type: string): Record<string, any>[] {
  return mockSend.mock.calls.filter((c) => c[0] === type).map((c) => c[1]);
}

describe('InlinePtyTerminal when the emulator fails to load', () => {
  it('says so on the block and ends a spawn that never went out, as a refused spawn does', async () => {
    const logged = vi.spyOn(console, 'error').mockImplementation(() => {});
    const onSessionExited = vi.fn();
    const block = mountBlock({ executionId: 'exec-spawn', onSessionExited });

    await vi.waitFor(() => expect(block.querySelector('[role="alert"]')).not.toBeNull());
    // What the failure DOES is waited for (bounded only by the hang bound); the pause below is only
    // in front of what it must NOT do, where a slow machine can make the check weaker, never fail it.
    await vi.waitFor(() => {
      expect(block.querySelector('.inline-pty')!.classList.contains('exited')).toBe(true);
      expect(onSessionExited).toHaveBeenCalledWith('', -1);
    });
    await new Promise((resolve) => setTimeout(resolve, 200));
    await tick();

    expect(block.querySelector('[role="alert"]')!.textContent).toMatch(/^Terminal failed to load: \S/);
    expect(sent('process:spawn')).toHaveLength(0);
    expect(logged).toHaveBeenCalledWith(expect.stringContaining('[pty]'), expect.anything());
  });

  it('keeps an attach block alive: its process is still running on the server', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const onSessionExited = vi.fn();
    const block = mountBlock({ executionId: 'exec-attach', attachSessionId: 'proc-9', onSessionExited });

    await vi.waitFor(() => expect(block.querySelector('[role="alert"]')).not.toBeNull());
    await new Promise((resolve) => setTimeout(resolve, 200));
    await tick();

    expect(block.querySelector('.inline-pty')!.classList.contains('exited')).toBe(false);
    expect(onSessionExited).not.toHaveBeenCalled();
    expect(sent('process:attach')).toHaveLength(0);
  });
});
