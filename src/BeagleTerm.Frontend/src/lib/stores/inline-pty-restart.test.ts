import { describe, it, expect, vi, beforeEach } from 'vitest';
import {
  followBackgroundRefusal, resetBackgroundAttaches, restartInlinePty, resumeInlinePty, RESTART_OWNER_GONE,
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

  it('refuses without a directory, before asking anything, and offers the choice', () => {
    const resolve = vi.fn();
    const locate = vi.fn();
    const { spawn, d } = deps({ resolve, cwd: { locate, suggest: () => '/home/u/proj' } });
    expect(restartInlinePty(d, 'owner', { command: 'cdsp' }, 'sm-1')).toEqual({
      ok: false, message: RESTART_NEEDS_CWD, chooseCwd: { suggested: '/home/u/proj' }
    });
    expect(resolve).not.toHaveBeenCalled();
    // `cdsp` names no claude conversation: nothing for the host to prove.
    expect(locate).not.toHaveBeenCalled();
    expect(spawn).not.toHaveBeenCalled();
  });

  // The user's report: `claude --continue` recorded before rows carried cwd. --continue is "the
  // newest conversation of THE directory", so it cannot be mapped back to one; never guessed.
  it('never guesses a directory for --continue or a bare claude', async () => {
    for (const command of ['claude --continue --dangerously-skip-permissions', 'claude']) {
      const locate = vi.fn(async () => '/somewhere');
      const { spawn, d } = deps({ cwd: { locate } });
      const result = await restartInlinePty(d, 'owner', { command }, 'sm-1');
      expect(result).toMatchObject({ ok: false, message: RESTART_NEEDS_CWD, chooseCwd: {} });
      expect(locate).not.toHaveBeenCalled();
      expect(spawn).not.toHaveBeenCalled();
    }
  });

  it('runs in the directory the user chose, resumed as recorded', async () => {
    const resolve = vi.fn(async () => ['claude', '--continue', '--dangerously-skip-permissions']);
    const { spawn, d } = deps({ resolve });
    const result = await restartInlinePty(d, 'owner',
      { command: 'claude --continue --dangerously-skip-permissions' }, 'sm-1', { cwd: '  /home/u/proj ' });
    expect(result).toEqual({ ok: true });
    expect(resolve).toHaveBeenCalledWith('claude --continue --dangerously-skip-permissions', { sessionManagerId: 'sm-1', cwd: '/home/u/proj' });
    expect(spawn.mock.calls[0][2]).toMatchObject({
      command: 'claude', args: ['--continue', '--dangerously-skip-permissions'], cwd: '/home/u/proj'
    });
  });

  it('a recorded directory wins over any choice', () => {
    const { spawn, d } = deps();
    restartInlinePty(d, 'owner', { command: 'htop', argv: ['htop'], cwd: '/w' }, 'sm-1', { cwd: '/elsewhere' });
    expect(spawn.mock.calls[0][2]).toMatchObject({ cwd: '/w' });
  });

  it('proves the directory from the claude conversation the argv names', async () => {
    const id = '3de68b43-0f5c-4a3e-9d2b-0123456789ab';
    const locate = vi.fn(async () => '/home/u/proj');
    const { spawn, d } = deps({ cwd: { locate } });
    const result = await restartInlinePty(d, 'owner',
      { command: `claude --resume ${id}`, argv: ['claude', '--resume', id] }, 'sm-1');
    expect(locate).toHaveBeenCalledWith(id, 'sm-1');
    expect(result).toEqual({ ok: true });
    expect(spawn.mock.calls[0][2]).toMatchObject({ command: 'claude', args: ['--resume', id], cwd: '/home/u/proj' });
  });

  it('asks the user when the host cannot prove the conversation\'s directory', async () => {
    const id = '3de68b43-0f5c-4a3e-9d2b-0123456789ab';
    for (const locate of [vi.fn(async () => null), vi.fn(async () => { throw new Error('gone'); })]) {
      const { spawn, d } = deps({ cwd: { locate, suggest: () => '/home/u' } });
      const result = await restartInlinePty(d, 'owner', { command: `claude -r ${id}` }, 'sm-1');
      expect(result).toEqual({ ok: false, message: RESTART_NEEDS_CWD, chooseCwd: { suggested: '/home/u' } });
      expect(spawn).not.toHaveBeenCalled();
    }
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

    it('continues the restart only, never the attach that follows a refusal (auto-continue)', async () => {
      const { listeners, onceExited } = watched();
      const { spawn, d } = deps({ onceExited });
      const ask = { text: 'continue', cut: 'daemon-a' };
      await restartInlinePty(d, 'owner', { command: 'claude', argv: ['claude'], cwd: '/w' }, 'sm-1', undefined, ask);
      expect(spawn.mock.calls[0][2]).toMatchObject({ autoContinue: ask });
      listeners.get('pty-new')!({ exitCode: 1, screen: REFUSAL });
      expect(spawn).toHaveBeenCalledTimes(2);
      expect(spawn.mock.calls[1][2]).not.toHaveProperty('autoContinue');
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

describe('resumeInlinePty', () => {
  it('carries auto-continue\'s ask on the resume spawn, and nothing when there is none', () => {
    const { spawn, d } = deps();
    const ask = { text: 'continue', cut: 'daemon-a' };
    expect(resumeInlinePty(d, 'owner', { argv: ['claude', '--resume', 'abc'], cwd: '/w' }, 'sm-1', ask)).toEqual({ ok: true });
    expect(spawn.mock.calls[0][2]).toEqual({ command: 'claude', args: ['--resume', 'abc'], sessionManagerId: 'sm-1', cwd: '/w', autoContinue: ask });
    resumeInlinePty(d, 'owner', { argv: ['claude'], cwd: '/w' }, 'sm-1');
    expect(spawn.mock.calls[1][2]).not.toHaveProperty('autoContinue');
  });
});
