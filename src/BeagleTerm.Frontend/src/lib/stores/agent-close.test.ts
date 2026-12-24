import { describe, it, expect, vi, beforeEach } from 'vitest';

const sent: Array<{ type: string; payload: unknown }> = [];
const toasts: string[][] = [];
let outcome: { ok: true; value: unknown } | { ok: false; error: { message: string } };

vi.mock('$lib/stores/messages', () => ({
  send: (type: string, payload: unknown) => sent.push({ type, payload })
}));

vi.mock('$lib/stores/rpc', () => ({
  tryRequest: vi.fn(async () => outcome)
}));

vi.mock('$lib/stores/notifications.svelte', () => ({
  notificationStore: { record: () => ({}), showToast: (...args: string[]) => toasts.push(args) }
}));

let killOutcome: { ok: true } | { ok: false; reason: string; message: string };
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: { killProcess: vi.fn(async () => killOutcome) }
}));

import { closeAgentSession, closeClaudeProcess, closeInlineTerminal } from './agent-close';
import { tryRequest } from '$lib/stores/rpc';
import { processStore } from '$lib/stores/process.svelte';

describe('closeAgentSession', () => {
  beforeEach(() => {
    sent.length = 0;
    toasts.length = 0;
    vi.mocked(tryRequest).mockClear();
  });

  it('forgets the desktop record once the host confirmed the close', async () => {
    outcome = { ok: true, value: { sessionId: 's1' } };

    expect(await closeAgentSession('acp:close', 's1')).toBe(true);

    expect(tryRequest).toHaveBeenCalledWith('acp:close', { sessionId: 's1' });
    expect(sent).toEqual([{ type: 'desktop:forgetAttachment', payload: { id: 's1' } }]);
    expect(toasts).toHaveLength(0);
  });

  it('keeps the record and says so when the close did not happen', async () => {
    outcome = { ok: false, error: { message: 'Could not close the agent session on its host.' } };

    expect(await closeAgentSession('acp:close', 's1')).toBe(false);

    // The record is the only thing that can bring a still-running agent back on screen.
    expect(sent).toHaveLength(0);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][1]).toContain('Could not close the agent session');
  });
});

// /claude's agent is a pipes process. Its close used to send process:kill and forget the record
// in the same breath, so a kill that never landed left a running CLI that nothing pointed at.
describe('closeClaudeProcess', () => {
  beforeEach(() => {
    sent.length = 0;
    toasts.length = 0;
    vi.mocked(tryRequest).mockClear();
    vi.mocked(processStore.killProcess).mockClear();
  });

  it('kills the CLI on its own host and forgets the record only once the kill is confirmed', async () => {
    killOutcome = { ok: true };

    expect(await closeClaudeProcess('proc-1', 'sm-wsl')).toBe(true);

    expect(processStore.killProcess).toHaveBeenCalledWith('proc-1', { sessionManagerId: 'sm-wsl' });
    expect(sent).toEqual([{ type: 'desktop:forgetAttachment', payload: { id: 'proc-1' } }]);
    expect(toasts).toHaveLength(0);
  });

  it('keeps the record and says so when the kill was not confirmed', async () => {
    killOutcome = { ok: false, reason: 'timeout', message: 'The host did not confirm the process was stopped.' };

    expect(await closeClaudeProcess('proc-1', 'sm-wsl')).toBe(false);

    expect(sent).toHaveLength(0);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][0]).toBe('Could not close the Claude chat');
    expect(toasts[0][1]).toContain('did not confirm');
  });

  it('discards a recovered transcript, not a process, and forgets the record on the answer', async () => {
    outcome = { ok: true, value: { result: { found: true } } };

    expect(await closeClaudeProcess('proc-dead', 'sm-1', { recovered: true })).toBe(true);

    expect(processStore.killProcess).not.toHaveBeenCalled();
    expect(tryRequest).toHaveBeenCalledWith('process:transcript',
      { processId: 'proc-dead', sessionManagerId: 'sm-1', forget: true }, expect.any(Object));
    expect(sent).toEqual([{ type: 'desktop:forgetAttachment', payload: { id: 'proc-dead' } }]);
  });

  it('keeps a recovered record whose transcript delete was refused', async () => {
    outcome = { ok: false, error: { message: 'process.transcript failed' } };

    expect(await closeClaudeProcess('proc-dead', 'sm-1', { recovered: true })).toBe(false);
    expect(sent).toHaveLength(0);
    expect(toasts).toHaveLength(1);
  });
});

// The block of an inline terminal used to send process:kill and forget the record in the same breath, as the chats did.
describe('closeInlineTerminal', () => {
  beforeEach(() => {
    sent.length = 0;
    toasts.length = 0;
  });

  it('forgets the record only once the host confirmed the end', async () => {
    let confirm!: (outcome: { ok: true }) => void;
    vi.mocked(processStore.killProcess).mockImplementationOnce(() => new Promise((resolve) => { confirm = resolve; }));

    const closed = closeInlineTerminal('proc-1', 'sm-wsl');
    expect(sent).toEqual([]);

    confirm({ ok: true });
    expect(await closed).toBe(true);
    expect(sent).toEqual([{ type: 'desktop:forgetAttachment', payload: { id: 'proc-1' } }]);
    expect(toasts).toEqual([]);
  });

  it('keeps the record of a terminal its host could not end, and says so', async () => {
    killOutcome = { ok: false, reason: 'backend', message: 'The host is not connected.' };

    expect(await closeInlineTerminal('proc-1', 'sm-wsl')).toBe(false);

    expect(sent).toEqual([]);
    expect(toasts).toHaveLength(1);
    expect(toasts[0][1]).toContain('bring the terminal back');
  });

  it('says nothing when the close of its session reports it', async () => {
    killOutcome = { ok: false, reason: 'backend', message: 'The host is not connected.' };

    expect(await closeInlineTerminal('proc-1', 'sm-wsl', { reported: true })).toBe(false);

    expect(sent).toEqual([]);
    expect(toasts).toEqual([]);
  });
});
