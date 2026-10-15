// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL editor; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { handlers, mockSend, mockLoadProfiles } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn(),
  mockLoadProfiles: vi.fn(async () => {})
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
vi.mock('$lib/stores/session.svelte', () => ({
  sessionStore: {
    profiles: [],
    profilesByKind: {},
    loadProfiles: (...a: unknown[]) => mockLoadProfiles(...(a as [])),
    createProfile: vi.fn(),
    updateProfile: vi.fn(),
    deleteProfile: vi.fn(),
    detectWslDistros: vi.fn(async () => []),
    detectDockerContainers: vi.fn(async () => [])
  }
}));

import { mount, unmount, tick } from 'svelte';
import ConnectionEditor from './ConnectionEditor.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

function importButton(): HTMLButtonElement {
  return [...host!.querySelectorAll('button')].find((b) =>
    /Import SSH|Importing/.test(b.textContent ?? '')) as HTMLButtonElement;
}

function importRequestId(): string {
  const call = mockSend.mock.calls.findLast(([type]) => type === 'profile:import-ssh');
  return (call![1] as { correlationId: string }).correlationId;
}

async function open() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConnectionEditor as never, { target: host, props: { onClose: vi.fn() } }) as Record<string, unknown>;
  await settle();
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  handlers.clear();
  mockSend.mockClear();
  mockLoadProfiles.mockClear();
  vi.useRealTimers();
});

describe('ConnectionEditor SSH import', () => {
  it('stays "Importing..." until the import actually answers, however long that takes', async () => {
    vi.useFakeTimers();
    await open();
    importButton().click();
    await settle();
    expect(importButton().textContent).toContain('Importing...');
    expect(importButton().disabled).toBe(true);

    // Well past the old fixed 2s timer, with progress ticks keeping the request alive.
    for (let i = 0; i < 3; i++) {
      await vi.advanceTimersByTimeAsync(2_000);
      deliver('rpc:progress', { correlationId: importRequestId() });
    }
    await settle();
    expect(importButton().textContent).toContain('Importing...');

    deliver('profile:list:result', { correlationId: importRequestId(), profiles: [] });
    await settle();
    expect(importButton().textContent).toContain('Import SSH');
    expect(importButton().disabled).toBe(false);
    expect(mockLoadProfiles).toHaveBeenCalledTimes(1);
    expect(host!.querySelector('.import-error')).toBeNull();
  });

  it('shows the failure and re-enables the button when the import fails', async () => {
    await open();
    importButton().click();
    await settle();

    deliver('profile:error', { correlationId: importRequestId(), error: 'cannot read ~/.ssh/config' });
    await settle();

    expect(importButton().textContent).toContain('Import SSH');
    expect(importButton().disabled).toBe(false);
    expect(host!.querySelector('.import-error')?.textContent).toContain('cannot read ~/.ssh/config');
    expect(mockLoadProfiles).not.toHaveBeenCalled();
  });

  it('clears a previous failure when the import is retried', async () => {
    await open();
    importButton().click();
    await settle();
    deliver('profile:error', { correlationId: importRequestId(), error: 'boom' });
    await settle();
    expect(host!.querySelector('.import-error')).not.toBeNull();

    importButton().click();
    await settle();
    expect(host!.querySelector('.import-error')).toBeNull();
  });
});
