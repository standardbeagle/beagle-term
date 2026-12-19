import { describe, it, expect, vi } from 'vitest';
import { parseHandover, handoverNotice, openInTerminalBlocked, handoverRefusalCode, openTerminalAsChat } from './claude-handover';
import { RpcError } from './rpc';

describe('claude handover (D8)', () => {
  it('parses the daemon\'s handover and rejects what is not one', () => {
    expect(parseHandover(null)).toBeNull();
    expect(parseHandover({ state: 'chat' })).toBeNull();
    expect(parseHandover({ state: 'bogus' })).toBeNull();
    const h = parseHandover({
      state: 'terminal', sessionId: 's', cwd: '/w', terminalProcessId: 't', terminalLive: true,
      canReturn: false, returnBlocked: 'Exit it there'
    });
    expect(h).toMatchObject({ state: 'terminal', terminalProcessId: 't', terminalLive: true, canReturn: false, returnBlocked: 'Exit it there' });
  });

  it('Back to chat is enabled only by the daemon\'s verdict', () => {
    const onBack = vi.fn();
    const inTerminal = handoverNotice(parseHandover({ state: 'terminal', canReturn: false, returnBlocked: 'Still running' })!, onBack);
    expect(inTerminal.message).toMatch(/Continuing in a terminal/);
    expect(inTerminal.restartLabel).toBe('Back to chat');
    expect(inTerminal.restartDisabledReason).toBe('Still running');

    const exited = handoverNotice(parseHandover({ state: 'terminal-exited', canReturn: true })!, onBack);
    expect(exited.restartDisabledReason).toBeNull();
    exited.onRestart();
    expect(onBack).toHaveBeenCalledOnce();

    const failed = handoverNotice(parseHandover({ state: 'terminal-exited', canReturn: true, terminalError: 'claude not found' })!, onBack);
    expect(failed.message).toMatch(/could not be opened \(claude not found\)/);
  });

  it('Open in terminal says why it is unavailable', () => {
    const base = { sessionId: 'id', connected: true, handedOver: false, busy: false };
    expect(openInTerminalBlocked(base)).toBeNull();
    expect(openInTerminalBlocked({ ...base, sessionId: null })).toMatch(/not started its conversation/);
    expect(openInTerminalBlocked({ ...base, connected: false })).toMatch(/not running/);
    expect(openInTerminalBlocked({ ...base, handedOver: true })).toMatch(/already continuing/);
  });

  it('reads the refusal reason from the error reply', () => {
    expect(handoverRefusalCode({ payload: { code: 'turn-running' } })).toBe('turn-running');
    expect(handoverRefusalCode({ payload: {} })).toBeNull();
    expect(handoverRefusalCode({})).toBeNull();
  });
});

describe('Open as chat panel (terminal → /claude chat)', () => {
  const refused = (code: string, message: string) =>
    ({ ok: false as const, error: new RpcError('backend', 'process:handover', 'c1', message, { code }) });
  const started = { ok: true as const, value: { chatProcessId: 'chat-1', sessionManagerId: 'sm-1', sessionId: 's' } };

  it('opens the chat the daemon started, on the session manager it names', async () => {
    const request = vi.fn().mockResolvedValue(started);
    const open = vi.fn();
    const id = await openTerminalAsChat({ processId: 't1', sessionManagerId: 'sm-0' },
      { request, confirm: () => { throw new Error('nothing to confirm'); }, open, notify: vi.fn() });
    expect(id).toBe('chat-1');
    expect(request).toHaveBeenCalledWith({ processId: 't1', sessionManagerId: 'sm-0', to: 'chat' });
    expect(open).toHaveBeenCalledWith('chat-1', 'sm-1');
  });

  it('asks in the daemon\'s words before stopping background work, and stops it only on yes', async () => {
    const request = vi.fn()
      .mockResolvedValueOnce(refused('background-work', 'Claude still has background work running: 1 shell.'))
      .mockResolvedValueOnce(started);
    const confirm = vi.fn().mockReturnValue(true);
    const open = vi.fn();
    await openTerminalAsChat({ processId: 't1' }, { request, confirm, open, notify: vi.fn() });
    expect(confirm.mock.calls[0][0]).toContain('1 shell');
    expect(request).toHaveBeenLastCalledWith({ processId: 't1', sessionManagerId: undefined, to: 'chat', confirmStop: true });
    expect(open).toHaveBeenCalledWith('chat-1', 'sm-1');
  });

  it('changes nothing when the user says no', async () => {
    const request = vi.fn().mockResolvedValueOnce(refused('background-work', 'Claude still has background work running: 1 subagent.'));
    const open = vi.fn();
    const id = await openTerminalAsChat({ processId: 't1' }, { request, confirm: () => false, open, notify: vi.fn() });
    expect(id).toBeNull();
    expect(request).toHaveBeenCalledTimes(1);
    expect(open).not.toHaveBeenCalled();
  });

  it('says why when the daemon refuses (a turn is running) and never retries with a stop', async () => {
    const request = vi.fn().mockResolvedValue(refused('turn-running', 'Claude is answering in the terminal.'));
    const notify = vi.fn();
    const confirm = vi.fn();
    expect(await openTerminalAsChat({ processId: 't1' }, { request, confirm, open: vi.fn(), notify })).toBeNull();
    expect(confirm).not.toHaveBeenCalled();
    expect(request).toHaveBeenCalledTimes(1);
    expect(notify).toHaveBeenCalledWith('Claude is answering in the terminal.');
  });
});
