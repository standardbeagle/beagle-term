import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { desktopStore } from './desktop.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { runTypedLine } from './pty-route';
import type { ExecutionTarget } from './execution-actions.svelte';

const target: ExecutionTarget = { desktopId: 'd1', processId: 'p1' };

beforeEach(() => {
  vi.spyOn(desktopStore, 'resolveExecutionTarget').mockReturnValue({ id: 'p1', type: 'powershell', sessionId: 's-1', sessionManagerId: 'sm-1' } as never);
  vi.spyOn(sessionManagerStore, 'getCwd').mockReturnValue(undefined);
  vi.spyOn(sessionManagerStore, 'getSessionManager').mockReturnValue(undefined);
});
afterEach(() => { vi.restoreAllMocks(); });

/** The first `codex` in a fresh window ran inside the shell session: no terminal of its own, so no question cards. */
describe('the first line, typed before there is a shell', () => {
  it('is routed by the host, and a program gets a terminal on its tab', () => {
    const exec = vi.spyOn(desktopStore, 'executeOn').mockReturnValue(true);
    const open = vi.spyOn(desktopStore, 'createPtyExecutionOn').mockReturnValue('e1');
    expect(runTypedLine(target, 'cx "say hi"')).toBe(true);
    const route = exec.mock.calls[0][4];
    expect(route?.(null, ['codex', '--yolo', 'say hi'])).toBe('e1');
    expect(open).toHaveBeenCalledWith(target, 'cx "say hi"', { command: 'codex', args: ['--yolo', 'say hi'], psSessionId: 's-1', sessionManagerId: 'sm-1' });
    // A daemon too old to send an argv.
    route?.(null, null);
    expect(open).toHaveBeenLastCalledWith(target, 'cx "say hi"', expect.objectContaining({ command: 'cx', args: ['say hi'] }));
  });

  it('is what the window sends its waiting lines through', () => {
    const app = readFileSync(fileURLToPath(new URL('../../App.svelte', import.meta.url)), 'utf8');
    expect(app).toContain('runTypedLine(launch.target, launch.command)');
  });
});
