import { describe, it, expect, vi } from 'vitest';
import { parseHandover, handoverNotice, openInTerminalBlocked, handoverRefusalCode } from './claude-handover';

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
