import { describe, it, expect } from 'vitest';
import { createAcpTerminals, describeExit, terminalIdsOf, MAX_ACP_TERMINALS } from './acp-terminals.svelte';

describe('acp terminals store', () => {
  it('folds a start and an exit into one terminal', () => {
    const t = createAcpTerminals();
    t.apply({ terminalId: 'p1', state: 'running', command: 'npm test', cwd: '/w', sessionManagerId: 'sm1' });
    expect(t.runningCount).toBe(1);
    t.apply({ terminalId: 'p1', state: 'exited', exitCode: 0, screen: 'ok' });
    const p1 = t.get('p1')!;
    expect(p1.state).toBe('exited');
    expect(p1.command).toBe('npm test');
    expect(p1.sessionManagerId).toBe('sm1');
    expect(p1.exitCode).toBe(0);
    expect(p1.screen).toBe('ok');
    expect(t.runningCount).toBe(0);
  });

  it('never revives an exited terminal from a replayed start', () => {
    const t = createAcpTerminals();
    t.apply({ terminalId: 'p1', state: 'exited', exitCode: 2 });
    t.apply({ terminalId: 'p1', state: 'running' });
    expect(t.get('p1')!.state).toBe('exited');
  });

  it("an attach's snapshot ends a terminal the replay left running that is no longer open", () => {
    const t = createAcpTerminals();
    t.apply({ terminalId: 'gone', state: 'running' });
    t.apply({ terminalId: 'live', state: 'running' });
    t.applySnapshot([{ terminalId: 'live', state: 'running' }]);
    expect(t.get('gone')!.state).toBe('exited');
    expect(t.get('live')!.state).toBe('running');
    expect(t.runningCount).toBe(1);
  });

  it('ignores payloads without an id and snapshots that are not lists', () => {
    const t = createAcpTerminals();
    t.apply({ state: 'running' });
    t.applySnapshot(null);
    expect(t.all).toEqual([]);
  });

  it('stays bounded, evicting ended terminals first', () => {
    const t = createAcpTerminals();
    t.apply({ terminalId: 'keep', state: 'running' });
    for (let i = 0; i < MAX_ACP_TERMINALS; i++) t.apply({ terminalId: 'e' + i, state: 'exited' });
    expect(t.all.length).toBe(MAX_ACP_TERMINALS);
    expect(t.get('keep')).toBeDefined();
    expect(t.get('e0')).toBeUndefined();
  });

  it("reads a call's terminal ids once each, in order", () => {
    expect(terminalIdsOf([
      { type: 'content' }, { type: 'terminal', terminalId: 'a' }, { type: 'terminal', terminalId: 'b' },
      { type: 'terminal', terminalId: 'a' }
    ])).toEqual(['a', 'b']);
  });

  it('describes how a terminal ended', () => {
    expect(describeExit({ exitCode: 0, signal: null })).toBe('exit 0');
    expect(describeExit({ exitCode: null, signal: 'SIGHUP' })).toBe('stopped (SIGHUP)');
    expect(describeExit({ exitCode: null, signal: null })).toBe('ended');
  });
});

import { chatActivityState } from './ai-chat.svelte';
import { STALL_AFTER_MS } from '$lib/utils/activity-state';

describe('a running agent terminal is the chat working', () => {
  const base = { isConnected: true, isProcessing: false, blockedOnUser: false, lastActivityAt: 0 };
  const now = STALL_AFTER_MS * 10;

  it('is working between turns while a terminal runs, never stalled', () => {
    expect(chatActivityState({ ...base, backgroundWork: 1 }, now)).toBe('working');
    expect(chatActivityState({ ...base, backgroundWork: 0 }, now)).toBe('ready');
  });

  it('a prompt still outranks it, and a silent turn still stalls', () => {
    expect(chatActivityState({ ...base, backgroundWork: 1, blockedOnUser: true }, now)).toBe('needs-input');
    expect(chatActivityState({ ...base, backgroundWork: 1, isProcessing: true }, now)).toBe('stalled');
  });
});
