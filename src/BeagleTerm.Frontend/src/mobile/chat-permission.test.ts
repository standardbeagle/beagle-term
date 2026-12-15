import { describe, it, expect } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import { ALLOW_ALL_NEEDS_TERMINAL, canAllowAll, levelChoices, setChatLevel, setRefusalText } from './chat-permission';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown>;

function fakeTransport(handlers: Record<string, Handler>) {
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: Pick<MobileTransport, 'request'> = {
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      if (!h) return { ok: false, error: new RpcError('backend', method, 'c', 'no handler') } as RpcOutcome<T>;
      return h(payload) as RpcOutcome<T>;
    }
  };
  return { transport, sent };
}

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });

describe('levelChoices and canAllowAll', () => {
  it('lets a device with Full terminal make every choice', () => {
    expect(canAllowAll(['observe', 'respond', 'terminal'])).toBe(true);
    expect(levelChoices(true).map((c) => [c.level, c.allowed])).toEqual([['ask', true], ['accept-edits', true], ['review', true], ['allow-all', true]]);
  });

  it('keeps Allow all visible but not allowed without it, with the reason', () => {
    expect(canAllowAll(['observe', 'respond'])).toBe(false);
    const allowAll = levelChoices(false).find((c) => c.level === 'allow-all')!;
    expect(allowAll).toEqual({ level: 'allow-all', allowed: false, reason: ALLOW_ALL_NEEDS_TERMINAL });
    expect(levelChoices(false).find((c) => c.level === 'review')!.allowed).toBe(false);
    expect(levelChoices(false).filter((c) => c.allowed).map((c) => c.level)).toEqual(['ask', 'accept-edits']);
  });
});

describe('setChatLevel (one chat, for a chat view)', () => {
  it('names the chat and its host, and answers with the host’s level', async () => {
    const t = fakeTransport({ 'acp:setPermission': (p) => ok({ sessionId: p.sessionId, level: 'accept-edits', answered: ['r1'] }) });
    const out = await setChatLevel(t.transport, { sessionId: 'acp_9', sessionManagerId: 'host:me@box:22' }, 'accept-edits');
    expect(out).toEqual({ ok: true, level: 'accept-edits' });
    expect(t.sent[0]).toEqual({ method: 'acp:setPermission', payload: { sessionId: 'acp_9', level: 'accept-edits', sessionManagerId: 'host:me@box:22' } });
  });

  it('names no host for this computer, and says why a refusal happened', async () => {
    const t = fakeTransport({
      'acp:setPermission': () => ({ ok: false, error: new RpcError('backend', 'acp:setPermission', 'c', 'Not allowed', { code: 'forbidden' }) })
    });
    expect(await setChatLevel(t.transport, { sessionId: 'acp_9' }, 'allow-all')).toEqual({ ok: false, text: ALLOW_ALL_NEEDS_TERMINAL });
    expect(t.sent[0].payload).toEqual({ sessionId: 'acp_9', level: 'allow-all' });
  });
});

describe('setRefusalText', () => {
  it('explains the Full terminal scope for a refused Allow all', () => {
    expect(setRefusalText({ message: 'Not allowed', payload: { code: 'forbidden' } }, 'allow-all')).toBe(ALLOW_ALL_NEEDS_TERMINAL);
    expect(setRefusalText({ message: 'x', payload: { code: 'unsupported' } }, 'ask')).toMatch(/older than permission levels/);
    expect(setRefusalText({ message: 'Allow all is set only by the user' }, 'allow-all')).toBe('Allow all is set only by the user');
  });
});
