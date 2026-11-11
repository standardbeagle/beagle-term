import { describe, it, expect, vi } from 'vitest';
import { restartInlinePty, RESTART_OWNER_GONE, type InlinePtyRestartDeps } from './inline-pty-restart';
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

  it('expands an argv-less record through the session, then applies the resume rule', async () => {
    const resolve = vi.fn(async () => 'claude --dangerously-skip-permissions');
    const { spawn, d } = deps({ resolve });
    const result = await restartInlinePty(d, 'owner', { command: '/x cdsp', cwd: '/w' }, 'sm-1');

    expect(resolve).toHaveBeenCalledWith('cdsp', 'sm-1');
    expect(result).toEqual({ ok: true });
    expect(spawn.mock.calls[0][2]).toMatchObject({ command: 'claude', args: ['--continue', '--dangerously-skip-permissions'] });
  });

  it('runs the typed line when the session has no expansion or cannot answer', async () => {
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
});
