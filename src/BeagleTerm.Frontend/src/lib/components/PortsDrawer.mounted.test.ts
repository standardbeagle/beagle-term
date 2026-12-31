// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL drawer on the real store; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const wire = vi.hoisted(() => ({
  handlers: new Map<string, (payload: unknown) => void>(),
  sent: [] as { type: string; payload: unknown }[],
}));
vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => { wire.sent.push({ type, payload }); },
  on: (type: string, handler: (payload: unknown) => void) => {
    wire.handlers.set(type, handler);
    return () => { wire.handlers.delete(type); };
  },
}));
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { record: () => ({}), showToast: vi.fn() } }));
vi.mock('$lib/stores/browser-open', () => ({ openPage: vi.fn() }));
vi.mock('$lib/utils/source', () => ({ getHostname: () => 'box' }));

import { flushSync, mount, unmount } from 'svelte';
import { portForwardStore } from '$lib/stores/port-forward.svelte';
import PortsDrawer from './PortsDrawer.svelte';

let drawer: ReturnType<typeof mount> | null = null;

function detect(policy: 'ask' | 'always' | 'never') {
  wire.handlers.get('forward:detected')!({
    sessionManagerId: 'sm-a', host: 'box', remotePort: 5173, protocol: 'tcp', processName: 'node', policy, active: false,
  });
  flushSync();
}
const button = () => document.querySelector<HTMLButtonElement>('[data-testid="port-ask-again"]');

describe('PortsDrawer: a saved answer', () => {
  beforeEach(() => {
    portForwardStore.initialize();
    drawer = mount(PortsDrawer, { target: document.body, props: { sessionManagerId: 'sm-a', onClose: () => {} } });
    flushSync();
    wire.sent.length = 0;
  });
  afterEach(async () => {
    if (drawer) await unmount(drawer);
    drawer = null;
    portForwardStore.cleanup();
    document.body.innerHTML = '';
  });

  it.each(['always', 'never'] as const)('"%s" stands on the row and is taken back there', (policy) => {
    detect(policy);
    expect(document.querySelector('.port-svc')!.textContent).toBe(`node · ${policy}`);

    button()!.click();
    flushSync();

    expect(wire.sent).toEqual([{ type: 'forward:policy:set', payload: { sessionManagerId: 'sm-a', remotePort: 5173, policy: 'ask' } }]);
    expect(document.querySelector('.port-svc')!.textContent).toBe('node');
    expect(button()).toBeNull();
  });

  it('a port without a saved answer has nothing to take back', () => {
    detect('ask');
    expect(button()).toBeNull();
  });
});
