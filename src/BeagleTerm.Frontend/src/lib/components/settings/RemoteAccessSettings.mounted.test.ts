// @vitest-environment happy-dom
/**
 * Settings → Remote access, a web host on another computer: what the page shows never claims more than the web host
 * confirmed. A refused scope change leaves the box as it was, and a list that could not be read is not "no devices".
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
const request = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', () => ({ request }));

import { mount, unmount } from 'svelte';
import RemoteAccessSettings from './RemoteAccessSettings.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
});

const device = { id: 'd_one', label: 'Phone', fingerprint: 'ab', scopes: ['terminal'], createdAt: '2026-01-01T00:00:00Z', lastSeenAt: '2026-01-01T00:00:00Z', connected: 0 };

function render(answers: Record<string, () => unknown>) {
  request.mockImplementation(async (type: string) => {
    if (answers[type]) return answers[type]();
    if (type === 'remote:status') return { tailscale: { state: 'missing', dnsName: null, serving: false, url: null }, host: { running: false, port: null, url: null } };
    if (type === 'remote:hostWebHosts') return { hosts: [{ connectionKey: 'me@server:22', hostLabel: 'server', webHosts: [{ id: 'wh-1', origin: 'https://server.example' }] }] };
    return { devices: [] };
  });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(RemoteAccessSettings, { target: host }) as Record<string, unknown>;
}
const box = () => host!.querySelector<HTMLInputElement>('[data-testid="remote-other-full-terminal"]');
const fail = () => {
  throw new Error('That web host did not confirm the change.');
};

describe('devices of a web host on another computer', () => {
  it('puts a box back when the change was not confirmed', async () => {
    render({ 'remote:hostDevices': () => ({ devices: [device] }), 'remote:hostSetScope': fail });
    await vi.waitFor(() => expect(box()?.checked).toBe(true));
    box()!.click();
    await vi.waitFor(() => expect(host!.querySelector('[data-testid="remote-problem"]')).not.toBeNull());
    await vi.waitFor(() => expect(box()!.checked).toBe(true));
  });

  it('does not say there are no devices when the list could not be read', async () => {
    render({ 'remote:hostDevices': fail });
    await vi.waitFor(() => expect(host!.textContent).toContain('has not been read'));
    expect(host!.textContent).not.toContain('No devices paired with it yet.');
  });
});
