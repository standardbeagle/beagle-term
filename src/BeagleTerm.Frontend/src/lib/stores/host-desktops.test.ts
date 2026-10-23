import { describe, it, expect, vi, beforeEach } from 'vitest';

const tryRequest = vi.fn();
const attachOwnedDesktop = vi.fn();
const createDesktop = vi.fn(() => 'new-id');
const sessionManagers = vi.hoisted(() => new Map<string, any>());

vi.mock('./rpc', () => ({ tryRequest: (...a: unknown[]) => tryRequest(...a) }));
vi.mock('./desktop.svelte', () => ({
  desktopStore: {
    attachOwnedDesktop: (...a: unknown[]) => attachOwnedDesktop(...a),
    createDesktop: (...a: unknown[]) => createDesktop(...(a as []))
  }
}));
vi.mock('./session-manager.svelte', () => ({ sessionManagerStore: { sessionManagers } }));
vi.mock('./notifications.svelte', () => ({ notificationStore: { showToast: vi.fn() } }));

import { hostDesktopsStore, connectedHostUris, toHostDesktop } from './host-desktops.svelte';

const HOST = 'workspace://me@box:22';
const rec = (id: string, detachedAt?: string) => ({ id, name: id, detachedAt, processes: [{ id: 'p' }] });

beforeEach(() => {
  tryRequest.mockReset();
  attachOwnedDesktop.mockReset();
  sessionManagers.clear();
  hostDesktopsStore.reset();
});

describe('connectedHostUris', () => {
  it('lists distinct connected non-local hosts only', () => {
    expect(
      connectedHostUris([
        { connectionKind: 'local', connectionUri: null, state: 'connected' },
        { connectionKind: 'ssh', connectionUri: HOST, state: 'connected' },
        { connectionKind: 'ssh', connectionUri: HOST, state: 'connected' },
        { connectionKind: 'wsl', connectionUri: 'wsl://x', state: 'connecting' }
      ])
    ).toEqual([HOST]);
  });
});

describe('connectedHostUris (one daemon, two spellings)', () => {
  it('lists a daemon once when its sessions name it two ways', () => {
    expect(
      connectedHostUris([
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h:2232', connectionKey: 'u@h:2232', state: 'connected' },
        { connectionKind: 'ssh', connectionUri: 'workspace://u@h', connectionKey: 'u@h:2232', state: 'connected' }
      ])
    ).toEqual(['workspace://u@h']);
  });
});

describe('toHostDesktop', () => {
  it('counts processes', () => {
    expect(toHostDesktop(rec('a')).processCount).toBe(1);
  });
});

describe('hostDesktopsStore', () => {
  it('stores a listing', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(HOST);
    expect(hostDesktopsStore.listings[HOST].status).toBe('ok');
    expect(hostDesktopsStore.listings[HOST].desktops.map((d) => d.id)).toEqual(['a']);
  });

  it('asks a host once while its listing is still pending', async () => {
    let release!: (v: unknown) => void;
    tryRequest.mockImplementationOnce(() => new Promise((r) => { release = r; }));
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    const first = hostDesktopsStore.refresh(HOST);
    const second = hostDesktopsStore.refresh(HOST);
    expect(tryRequest).toHaveBeenCalledTimes(1);
    release({ ok: true, value: { status: 'ok', desktops: [] } });
    await Promise.all([first, second]);
    await hostDesktopsStore.refresh(HOST);
    expect(tryRequest).toHaveBeenCalledTimes(2);
  });

  it('keeps the last listing when the host cannot be asked', async () => {
    tryRequest.mockResolvedValueOnce({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(HOST);
    tryRequest.mockResolvedValueOnce({ ok: true, value: { status: 'unreachable', desktops: [] } });
    await hostDesktopsStore.refresh(HOST);
    expect(hostDesktopsStore.listings[HOST].status).toBe('unreachable');
    expect(hostDesktopsStore.listings[HOST].desktops).toHaveLength(1);
  });

  it('treats a failed request as unreachable, not empty', async () => {
    tryRequest.mockResolvedValue({ ok: false, error: { message: 'x' } });
    await hostDesktopsStore.refresh(HOST);
    expect(hostDesktopsStore.listings[HOST].status).toBe('unreachable');
  });

  it('attaches an attached desktop without a reattach round trip', async () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [rec('a')] } });
    await hostDesktopsStore.refresh(HOST);
    expect(await hostDesktopsStore.attach(HOST, 'a')).toBe(true);
    expect(attachOwnedDesktop).toHaveBeenCalledWith('a', [expect.objectContaining({ id: 'a' })]);
    expect(tryRequest.mock.calls.some((c) => c[0] === 'desktop:reattach')).toBe(false);
  });

  it('reattaches a detached desktop first', async () => {
    tryRequest.mockImplementation(async (type: string) =>
      type === 'desktop:reattach'
        ? { ok: true, value: { desktops: [rec('d')] } }
        : { ok: true, value: { status: 'ok', desktops: [rec('d', '2026-10-23')] } }
    );
    await hostDesktopsStore.refresh(HOST);
    expect(await hostDesktopsStore.attach(HOST, 'd')).toBe(true);
    expect(tryRequest.mock.calls.some((c) => c[0] === 'desktop:reattach')).toBe(true);
    expect(attachOwnedDesktop).toHaveBeenCalledWith('d', [expect.objectContaining({ id: 'd' })]);
  });

  it('creates on the chosen host', () => {
    tryRequest.mockResolvedValue({ ok: true, value: { status: 'ok', desktops: [] } });
    vi.useFakeTimers();
    try {
      hostDesktopsStore.createOn(HOST, 'N');
      expect(createDesktop).toHaveBeenCalledWith('N', HOST);
    } finally {
      vi.clearAllTimers();
      vi.useRealTimers();
    }
  });
});
