import { describe, it, expect } from 'vitest';
import { fallbackForegroundProcessId, successorForegroundProcessId } from './desktop-shared';
import { frontKindOf, getPlaceholder } from '$lib/utils/placeholder';

/**
 * An agent chat is a desktop process (`type: 'agent'`). It takes the front when the user puts it
 * there, but it is never what a desktop FALLS BACK to while a shell is available: the fallback is
 * restore's anchor for agent records nobody else claims, and a chat connects no session to claim
 * them with — nor does it take typed commands.
 */
describe('agent processes and the foreground', () => {
  const ps = { id: 'ps', type: 'powershell' as const };
  const tile = { id: 'tile', type: 'pty' as const };
  const chat = { id: 'chat', type: 'agent' as const };
  const none = () => false;

  it('falls back to a shell, then a tile, and to a chat only when it is all there is', () => {
    expect(fallbackForegroundProcessId([chat, tile, ps], none)).toBe('ps');
    expect(fallbackForegroundProcessId([chat, tile], none)).toBe('tile');
    expect(fallbackForegroundProcessId([chat], none)).toBe('chat');
    expect(fallbackForegroundProcessId([], none)).toBeNull();
  });

  it('hands the front from a docked chat to the shell beside it', () => {
    const procs = [{ ...chat, state: 'running' as const }, { ...ps, state: 'running' as const }];
    expect(successorForegroundProcessId(procs, 'chat', none)).toBe('ps');
  });

  it('never hands the front to a docked process: the next one on the desktop, else the one docked stays', () => {
    const live = [ps, tile, { id: 'ps2', type: 'powershell' as const }].map((p) => ({ ...p, state: 'running' as const }));
    expect(successorForegroundProcessId(live, 'ps', (id) => id === 'ps2')).toBe('tile');
    expect(successorForegroundProcessId(live, 'ps', (id) => id !== 'ps')).toBe('ps');
  });

  it('falls back to a docked shell only when everything left is docked', () => {
    expect(fallbackForegroundProcessId([ps, tile], (id) => id === 'ps')).toBe('tile');
    expect(fallbackForegroundProcessId([tile, ps], () => true)).toBe('ps');
  });

  it('a chat in front hides the command input like a tile does, and says why', () => {
    expect(frontKindOf(chat)).toBe('chat');
    expect(frontKindOf(tile)).toBe('terminal');
    expect(frontKindOf(ps)).toBe('session');
    expect(getPlaceholder(false, null, 0, 'chat')).toMatch(/chat is in front/);
  });
});

describe('a chat left in front comes back in front', () => {
  it('hands the front back once, and only while restore still holds it', async () => {
    const { agentProcesses } = await import('./agent-processes.svelte');

    agentProcesses.noteRestoredFront('d1', 'chat', 'ps');
    expect(agentProcesses.takeRestoredFront('d1', 'other-chat', 'ps')).toBe(false);
    expect(agentProcesses.takeRestoredFront('d1', 'chat', 'ps')).toBe(true);
    // Once: a later relink (a restart, a second restore pass) does not grab the front again.
    expect(agentProcesses.takeRestoredFront('d1', 'chat', 'ps')).toBe(false);

    // The user picked something else while the chat was reattaching: that choice stands.
    agentProcesses.noteRestoredFront('d2', 'chat', 'ps');
    expect(agentProcesses.takeRestoredFront('d2', 'chat', 'tile')).toBe(false);
  });
});
