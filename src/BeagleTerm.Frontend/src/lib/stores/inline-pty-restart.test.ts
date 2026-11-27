import { describe, it, expect, vi, beforeEach } from 'vitest';
import {
  followBackgroundRefusal, resetBackgroundAttaches, restartInlinePty, RESTART_OWNER_GONE,
  type InlinePtyRestartDeps
} from './inline-pty-restart';
import { DEFAULT_RESUME_RULES, RESTART_NEEDS_CWD } from '$lib/utils/process-resume';

function deps(over: Partial<InlinePtyRestartDeps> = {}) {
  const spawn = vi.fn((..._a: Parameters<InlinePtyRestartDeps['spawn']>) => 'pty-new' as string | null);
  return { spawn, d: { rules: () => DEFAULT_RESUME_RULES, spawn, ...over } satisfies InlinePtyRestartDeps };
}

describe('restartInlinePty', () => {
  it('runs the recorded argv, never asking for an expansion', async () => {
    const resolve = vi.fn();
    const { spawn, d } = deps({ resolve });
    const result = await restartInlinePty(d, 'owner', {
      command: 'cdsp -c', argv: ['claude', '--dangerously-skip-permissions', '-c'], cwd: '/w'
    }, 'sm-1');

    expect(result).toEqual({ ok: true });
    expect(resolve).not.toHaveBeenCalled();
    expect(spawn).toHaveBeenCalledWith('owner', 'claude --dangerously-skip-permissions -c', {
      command: 'claude', args: ['--dangerously-skip-permissions', '-c'], sessionManagerId: 'sm-1', cwd: '/w'
    });
  });

  it('launches an argv-less record through its host, then applies the resume rule', async () => {
    const resolve = vi.fn(async () => ['claude', '--dangerously-skip-permissions']);
    const { spawn, d } = deps({ resolve });
    const result = await restartInlinePty(d, 'owner', { command: '/x cdsp', cwd: '/w' }, 'sm-1');

    expect(resolve).toHaveBeenCalledWith('cdsp', { sessionManagerId: 'sm-1', cwd: '/w' });
    expect(result).toEqual({ ok: true });
    expect(spawn.mock.calls[0][2]).toMatchObject({ command: 'claude', args: ['--continue', '--dangerously-skip-permissions'] });
  });

  // The host's argv keeps a quoted argument whole; the typed line's fallback tokenizes the same way.
  it('keeps an argument with spaces as the host launched it', async () => {
    const resolve = vi.fn(async () => ['vim', '/home/u/a b.md']);
    const { spawn, d } = deps({ resolve });
    await restartInlinePty(d, 'owner', { command: "vim '~/a b.md'", cwd: '/w' });
    expect(spawn.mock.calls[0][2]).toMatchObject({ command: 'vim', args: ['/home/u/a b.md'] });
  });

  it('runs the typed line when the host has no answer or cannot be reached', async () => {
    for (const resolve of [vi.fn(async () => null), vi.fn(async () => { throw new Error('no reply'); })]) {
      const { spawn, d } = deps({ resolve });
      expect(await restartInlinePty(d, 'owner', { command: 'htop -d 5', cwd: '/w' })).toEqual({ ok: true });
      expect(spawn.mock.calls[0][2]).toMatchObject({ command: 'htop', args: ['-d', '5'] });
    }
  });

  it('refuses without a directory, before asking anything', () => {
    const resolve = vi.fn();
    const { spawn, d } = deps({ resolve });
    expect(restartInlinePty(d, 'owner', { command: 'cdsp' })).toEqual({ ok: false, message: RESTART_NEEDS_CWD });
    expect(resolve).not.toHaveBeenCalled();
    expect(spawn).not.toHaveBeenCalled();
  });

  it('says so when the pane it belonged to is gone', () => {
    const { d } = deps({ spawn: vi.fn(() => null) });
    expect(restartInlinePty(d, 'owner', { command: 'htop', argv: ['htop'], cwd: '/w' }))
      .toEqual({ ok: false, message: RESTART_OWNER_GONE });
  });

  describe('a resumed claude whose conversation is running in the background', () => {
    const REFUSAL =
      'Your most recent conversation is running in the background (session\n' +
      '3de68b43-664c-4b0e-80af-9994c068dc20). Use `claude agents` to find and attach to it, or\n' +
      '`claude --resume` to pick another session.';

    function watched() {
      const listeners = new Map<string, (exit: { exitCode: number | null; screen: string }) => void>();
      const onceExited = vi.fn((id: string, l: (exit: { exitCode: number | null; screen: string }) => void) => {
        listeners.set(id, l);
        return () => listeners.delete(id);
      });
      return { listeners, onceExited };
    }

    beforeEach(() => resetBackgroundAttaches());

    it('attaches to that session instead, keeping the prefix and the directory', async () => {
      const { listeners, onceExited } = watched();
      const { spawn, d } = deps({ onceExited });
      await restartInlinePty(d, 'owner', {
        command: 'cdsp', argv: ['env', 'X=1', 'claude', '--dangerously-skip-permissions'], cwd: '/w'
      }, 'sm-1');
      expect(spawn.mock.calls[0][2]).toMatchObject({
        command: 'env', args: ['X=1', 'claude', '--continue', '--dangerously-skip-permissions']
      });

      listeners.get('pty-new')!({ exitCode: 1, screen: REFUSAL });

      expect(spawn).toHaveBeenCalledTimes(2);
      expect(spawn.mock.calls[1]).toEqual(['owner', 'env X=1 claude attach 3de68b43-664c-4b0e-80af-9994c068dc20', {
        command: 'env', args: ['X=1', 'claude', 'attach', '3de68b43-664c-4b0e-80af-9994c068dc20'],
        sessionManagerId: 'sm-1', cwd: '/w'
      }]);
    });

    it('leaves any other exit alone', async () => {
      const { listeners, onceExited } = watched();
      const { spawn, d } = deps({ onceExited });
      await restartInlinePty(d, 'owner', { command: 'claude', argv: ['claude'], cwd: '/w' });
      listeners.get('pty-new')!({ exitCode: 0, screen: 'Goodbye!' });
      expect(spawn).toHaveBeenCalledTimes(1);
    });

    it('finds the session when the pane wrapped the refusal mid-id', () => {
      const { listeners, onceExited } = watched();
      const spawn = vi.fn(() => 'attach-1');
      followBackgroundRefusal('blk', { label: 'claude --continue', command: 'claude', args: ['--continue'], cwd: undefined, ruleId: 'claude' }, spawn, onceExited);
      // What the terminal hands over after joining wrapped rows: no break inside the id.
      listeners.get('blk')!({ exitCode: 1, screen: REFUSAL.replace(/\n/g, ' ') });
      expect(spawn).toHaveBeenCalledWith(expect.objectContaining({
        args: ['attach', '3de68b43-664c-4b0e-80af-9994c068dc20']
      }));
    });

    it('attaches once when two restarts are refused for the same conversation', () => {
      const { listeners, onceExited } = watched();
      const spawn = vi.fn(() => 'attach');
      const run = { label: 'claude --continue', command: 'claude', args: ['--continue'], cwd: '/w', ruleId: 'claude' };
      followBackgroundRefusal('tile-a', run, spawn, onceExited);
      followBackgroundRefusal('tile-b', run, spawn, onceExited);
      listeners.get('tile-a')!({ exitCode: 1, screen: REFUSAL });
      listeners.get('tile-b')!({ exitCode: 1, screen: REFUSAL });
      expect(spawn).toHaveBeenCalledTimes(1);
    });

    it('cancelling stops the watch and its timer', () => {
      vi.useFakeTimers();
      try {
        const { listeners, onceExited } = watched();
        const spawn = vi.fn(() => 'attach');
        const cancel = followBackgroundRefusal('blk', { label: 'claude', command: 'claude', args: [], cwd: undefined, ruleId: undefined }, spawn, onceExited);
        cancel();
        expect(listeners.has('blk')).toBe(false);
        expect(vi.getTimerCount()).toBe(0);
      } finally {
        vi.useRealTimers();
      }
    });

    it('stops watching once the refusal window has passed', async () => {
      vi.useFakeTimers();
      try {
        const { listeners, onceExited } = watched();
        const { d } = deps({ onceExited });
        await restartInlinePty(d, 'owner', { command: 'claude', argv: ['claude'], cwd: '/w' });
        expect(listeners.has('pty-new')).toBe(true);
        vi.advanceTimersByTime(60_000);
        expect(listeners.has('pty-new')).toBe(false);
      } finally {
        vi.useRealTimers();
      }
    });
  });
});
