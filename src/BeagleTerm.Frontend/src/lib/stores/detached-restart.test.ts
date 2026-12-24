import { describe, expect, it, vi } from 'vitest';
import { createDetachedRestart, type DetachedDesktopWire, type DetachedRestartDeps, type DetachedSpawn, type DetachedSpawned } from './detached-restart';

/**
 * A replace cut off terminals on a desktop nobody had open as a tab (detached). Nothing restored that desktop, so
 * nothing verified its terminals and the daemon's ledger said "restart" to nobody — the 2026-12-07 replace left one
 * working agent down for good. When a tab brings the host up, the detached desktop's casualties come back too, by
 * the daemon's rule, and the desktop's record moves to the new process.
 */

const shell = { id: 'tab-1', type: 'powershell', sourceKind: 'local', sourceUri: null, sessionKey: null };

function desktop(attachments: DetachedDesktopWire['attachments']): DetachedDesktopWire {
  return { id: 'd-detached', detachedAt: '2026-12-07T07:00:00Z', processes: [shell], attachments };
}

const pty = (id: string, instance = 'daemon-old') => ({
  id, kind: 'pty', ownerProcessId: 'tab-1', command: 'claude', daemonInstanceId: instance,
  payload: { cwd: '/home/me/work', argv: ['claude', '--dangerously-skip-permissions'] }
});

function harness(reply: Awaited<ReturnType<DetachedRestartDeps['list']>>) {
  const spawned: Array<{ info: { command?: string; args: string[]; cwd?: string; continueOf?: string }; done: (s: DetachedSpawned) => void }> = [];
  const deps: DetachedRestartDeps = {
    connect: vi.fn(async () => 'sm-1'),
    list: vi.fn(async () => reply),
    restart: vi.fn((rec, _sm, spawn) => {
      const id = spawn(rec.command, { command: rec.argv?.[0], args: [...(rec.argv ?? []).slice(1)], cwd: rec.cwd ?? undefined, continueOf: rec.continueOf });
      return id ? { ok: true as const, executionId: id } : { ok: false as const, message: 'no' };
    }),
    resume: vi.fn(() => ({ ok: false as const, message: 'unused' })),
    spawn: vi.fn((): DetachedSpawn => (info, onSpawned) => { spawned.push({ info, done: onSpawned }); return true; }),
    moveRecord: vi.fn(),
    keyOf: () => 'local',
    log: () => {}
  };
  return { deps, spawned, restart: createDetachedRestart(deps) };
}

describe('detached-restart', () => {
  it('restarts a detached desktop\'s cut-off terminal when its host comes up, and moves the record', async () => {
    const { deps, spawned, restart } = harness({
      verdicts: { 'old-1': { verdict: 'daemon-restarted' } },
      continuable: { 'old-1': { restart: true, continue: true, why: 'agent-was-working' } }
    });
    restart.setDetached([desktop([pty('old-1')])]);

    expect(await restart.hostUp('local', 'daemon-new')).toBe(1);
    expect(deps.connect).toHaveBeenCalledWith('d-detached', shell);
    expect(spawned).toHaveLength(1);
    // Named for the daemon's ledger: it takes the record once and continues the agent.
    expect(spawned[0].info).toMatchObject({ command: 'claude', args: ['--dangerously-skip-permissions'], cwd: '/home/me/work', continueOf: 'old-1' });

    spawned[0].done({ processId: 'new-1', daemonInstanceId: 'daemon-new', command: 'claude', args: [] });
    expect(deps.moveRecord).toHaveBeenCalledWith('d-detached', expect.objectContaining({ sessionId: 'old-1' }), 'tab-1',
      expect.objectContaining({ processId: 'new-1' }));

    // Never twice, whatever comes up again.
    expect(await restart.hostUp('local', 'daemon-new')).toBe(0);
    expect(spawned).toHaveLength(1);
  });

  it('connects nothing when the host\'s daemon is the one the records were made under (a reload, no restart)', async () => {
    const { deps, restart } = harness(null);
    restart.setDetached([desktop([pty('p-1', 'daemon-now')])]);
    expect(await restart.hostUp('local', 'daemon-now')).toBe(0);
    expect(deps.connect).not.toHaveBeenCalled();
  });

  it('leaves alone what the ledger does not restart, and what is not a proven casualty', async () => {
    const { spawned, restart } = harness({
      verdicts: { 'push-1': { verdict: 'daemon-restarted' }, 'unk-1': { verdict: 'unverified' } },
      continuable: { 'push-1': { restart: false, continue: false, why: 'not-rerunnable' } }
    });
    restart.setDetached([desktop([pty('push-1'), pty('unk-1')])]);
    expect(await restart.hostUp('local', 'daemon-new')).toBe(0);
    expect(spawned).toHaveLength(0);
  });

  it('leaves a shell that ended with the computer for the reattach, which says what ran in it', async () => {
    const { spawned, restart } = harness({
      verdicts: { 'old-1': { verdict: 'daemon-restarted' } },
      continuable: { 'old-1': {
        restart: true, continue: false, ready: false, why: 'computer-restarted', cwd: '/home/me/work',
        gone: { cause: 'machine', at: null, shell: true, folder: 'there', program: { name: 'npm', line: 'npm run dev' } }
      } }
    });
    restart.setDetached([desktop([pty('old-1')])]);
    expect(await restart.hostUp('local', 'daemon-new')).toBe(0);
    expect(spawned).toHaveLength(0);
  });

  it('ignores a desktop on another host, and one that is no longer detached', async () => {
    const { deps, restart } = harness(null);
    restart.setDetached([desktop([pty('p-1')]), { ...desktop([pty('p-2')]), id: 'tab-desktop', detachedAt: null }]);
    expect(await restart.hostUp('ssh:other', 'daemon-new')).toBe(0);
    expect(deps.connect).not.toHaveBeenCalled();
  });
});
