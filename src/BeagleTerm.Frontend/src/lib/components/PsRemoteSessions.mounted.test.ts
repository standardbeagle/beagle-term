// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const open = vi.hoisted(() => ({ managers: new Map<string, unknown>() }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { get sessionManagers() { return open.managers; } }
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));
const desktop = vi.hoisted(() => ({ activeDesktopId: 'd1', createAndConnectProcess: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({ desktopStore: desktop }));

import { mount, unmount, flushSync } from 'svelte';
import PsRemoteSessions from './PsRemoteSessions.svelte';
import { tryRequest } from '$lib/stores/rpc';
import { planView } from '$lib/stores/plan-view.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  open.managers.clear();
});

const LIMIT = { grantedSeconds: 3600, askedSeconds: 86400, capped: false, sentence: 'srv01 keeps this session for 1 hour after a lost connection.' };
const SAVED = { uri: 'psremote://me@srv01?transport=wsman', connectionKey: 'psremote:wsman:me@srv01:5985', hostLabel: 'srv01' };

/** The page of the SAVED connection, with one session open on `connectionUri`/`connectionKey`. */
function page(connectionUri: string, connectionKey: string, limit: unknown = LIMIT): string | null {
  open.managers.set('sm1', { id: 'sm1', connectionUri, connectionKey, remoteIdleLimit: limit });
  mounted = mount(PsRemoteSessions, { target: document.body, props: SAVED });
  flushSync();
  return document.querySelector('[data-testid="psremote-idle-limit"]')?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
}

describe('PsRemoteSessions: what the host granted', () => {
  it('shows it for a session opened from a URI typed by hand', () => {
    expect(page('psremote://SRV01', 'psremote:wsman:me@SRV01:5985')).toContain(LIMIT.sentence);
  });

  it('reads the standard endpoint by its name as the one a connection without a name uses', () => {
    expect(page('psremote://srv01?configuration=microsoft.powershell', 'psremote:wsman:me@srv01:5985/microsoft.powershell'))
      .toContain(LIMIT.sentence);
  });

  it('says who sets the limit where there is no command to offer', () => {
    const advice = 'The administrator of srv01 sets this limit on the endpoint JEA.Ops.';
    const text = page(SAVED.uri, SAVED.connectionKey, { ...LIMIT, capped: true, raise: { kind: 'winrm', reason: 'r', command: null, advice } });
    expect(text).toContain(advice);
    expect(text).not.toContain('Copy command');
  });

  it('does not show another endpoint, or another account, of the same computer', () => {
    expect(page('psremote://srv01?configuration=JEA.Ops', 'psremote:wsman:me@srv01:5985/JEA.Ops')).toBeNull();
    unmount(mounted!);
    expect(page('psremote://ops@srv01', 'psremote:wsman:ops@srv01:5985')).toBeNull();
  });
});

it('a session that is attached comes out from under a planning page', async () => {
  vi.mocked(tryRequest).mockResolvedValue({ ok: true, value: { sessions: [{ instanceId: 'i1', name: 'Night job', state: 'Disconnected', availability: 'None', uri: 'psremote://me@srv01?session=i1' }] } } as never);
  mounted = mount(PsRemoteSessions, { target: document.body, props: SAVED });
  planView.open('overview');
  const press = (text: string) => [...document.querySelectorAll('button')].find((b) => b.textContent?.trim() === text)!.click();
  press('List');
  await vi.waitFor(() => { flushSync(); expect(document.body.textContent).toContain('Night job'); });
  expect(planView.isOpen).toBe(true);
  press('Attach');
  await vi.waitFor(() => expect(desktop.createAndConnectProcess).toHaveBeenCalledOnce());
  expect(planView.isOpen).toBe(false);
});
