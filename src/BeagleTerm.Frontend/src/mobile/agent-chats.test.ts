import { describe, it, expect } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { LinkStatus, MobileTransport } from './transport';
import {
  ALLOW_ALL_NEEDS_TERMINAL,
  MAX_CHATS_PER_HOST,
  THIS_COMPUTER,
  canAllowAll,
  chatOrder,
  levelChoices,
  setChatLevel,
  chatPlace,
  createAgentChats,
  parseAcpChats,
  setRefusalText,
  type ChatHost
} from './agent-chats.svelte';

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown>;

function fakeTransport(handlers: Record<string, Handler>) {
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const links = new Set<(s: LinkStatus, r: boolean) => void>();
  const transport: Pick<MobileTransport, 'request' | 'onLink'> = {
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      if (!h) return { ok: false, error: new RpcError('backend', method, 'c', 'no handler') } as RpcOutcome<T>;
      return h(payload) as RpcOutcome<T>;
    },
    onLink: (h) => {
      links.add(h);
      return () => links.delete(h);
    }
  };
  return { transport, sent, link: (s: LinkStatus, r: boolean) => links.forEach((h) => h(s, r)) };
}

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });
const settle = () => new Promise((r) => setTimeout(r, 0));
const REMOTE: ChatHost = { via: 'host:me@box:22', hostKey: 'me@box:22', hostLabel: 'box' };
const chat = (over: Record<string, unknown> = {}) => ({
  sessionId: 'acp_1', agent: 'agy', project: 'web', folder: '/w/web', level: 'ask', attached: true, waiting: 0, ...over
});

describe('parseAcpChats', () => {
  it('keeps chats with a known level and stamps the host', () => {
    const rows = parseAcpChats({ chats: [chat(), chat({ sessionId: 'acp_2', level: 'yolo' }), { level: 'ask' }, null] }, REMOTE);
    expect(rows).toHaveLength(1);
    expect(rows[0]).toMatchObject({ sessionId: 'acp_1', agent: 'agy', level: 'ask', via: 'host:me@box:22', hostKey: 'me@box:22' });
  });

  it('reads waiting as a non-negative count and tolerates a missing list', () => {
    expect(parseAcpChats({ chats: [chat({ waiting: 2.7 })] }, THIS_COMPUTER)[0].waiting).toBe(2);
    expect(parseAcpChats({ chats: [chat({ waiting: -1 })] }, THIS_COMPUTER)[0].waiting).toBe(0);
    expect(parseAcpChats({}, THIS_COMPUTER)).toEqual([]);
    expect(parseAcpChats(null, THIS_COMPUTER)).toEqual([]);
  });

  it('bounds one host’s list', () => {
    const many = Array.from({ length: MAX_CHATS_PER_HOST + 5 }, (_, i) => chat({ sessionId: `acp_${i}` }));
    expect(parseAcpChats({ chats: many }, THIS_COMPUTER)).toHaveLength(MAX_CHATS_PER_HOST);
  });
});

describe('chatOrder and chatPlace', () => {
  it('puts waiting chats first, then Allow all', () => {
    const rows = parseAcpChats({ chats: [
      chat({ sessionId: 'a', agent: 'codex' }),
      chat({ sessionId: 'b', agent: 'agy', level: 'allow-all' }),
      chat({ sessionId: 'c', agent: 'zed', waiting: 1 })
    ] }, THIS_COMPUTER);
    expect(chatOrder(rows).map((r) => r.sessionId)).toEqual(['c', 'b', 'a']);
  });

  it('names a chat by its project, else its folder’s last part', () => {
    expect(chatPlace({ project: 'web', folder: '/w/web' })).toBe('web');
    expect(chatPlace({ project: null, folder: 'C:\\src\\api\\' })).toBe('api');
    expect(chatPlace({ project: null, folder: null })).toBeNull();
  });
});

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

describe('createAgentChats', () => {
  it('lists this computer and each online remote host by its route id', async () => {
    const t = fakeTransport({
      'acp:permissions': (p) => ok({ chats: p.sessionManagerId ? [chat({ sessionId: 'remote' })] : [chat({ sessionId: 'local' })] })
    });
    const hosts = [
      { sessionManagerId: 'host:me@box:22', connectionKey: 'me@box:22', hostLabel: 'box', state: 'online' },
      { sessionManagerId: 'host:me@down:22', connectionKey: 'me@down:22', hostLabel: null, state: 'offline' }
    ];
    const chats = createAgentChats(t.transport, () => hosts);
    chats.start();
    await settle();
    expect(t.sent.map((s) => s.payload)).toEqual([{}, { sessionManagerId: 'host:me@box:22' }]);
    expect(chats.chats.map((c) => c.sessionId).sort()).toEqual(['local', 'remote']);
    expect(chats.loaded).toBe(true);
    chats.stop();
  });

  it('sets a level on the chat’s host and shows what the host answered', async () => {
    let level = 'ask';
    const t = fakeTransport({
      'acp:permissions': () => ok({ chats: [chat({ level })] }),
      'acp:setPermission': (p) => {
        level = p.level as string;
        return ok({ sessionId: p.sessionId, level, answered: [] });
      }
    });
    const chats = createAgentChats(t.transport, () => [{ sessionManagerId: 'host:me@box:22', connectionKey: 'me@box:22', hostLabel: null, state: 'online' }]);
    chats.start();
    await settle();
    const remote = chats.chats.find((c) => c.via === 'host:me@box:22')!;
    expect(await chats.setLevel(remote, 'accept-edits')).toBeNull();
    expect(t.sent.find((s) => s.method === 'acp:setPermission')!.payload).toEqual({
      sessionId: 'acp_1', level: 'accept-edits', sessionManagerId: 'host:me@box:22'
    });
    expect(chats.chats.find((c) => c.via === 'host:me@box:22')!.level).toBe('accept-edits');
    chats.stop();
  });

  it('keeps the level and says why when the host refuses', async () => {
    const t = fakeTransport({
      'acp:permissions': () => ok({ chats: [chat()] }),
      'acp:setPermission': () => ({ ok: false, error: new RpcError('backend', 'acp:setPermission', 'c', 'Not allowed', { code: 'forbidden' }) })
    });
    const chats = createAgentChats(t.transport);
    chats.start();
    await settle();
    expect(await chats.setLevel(chats.chats[0], 'allow-all')).toBe(ALLOW_ALL_NEEDS_TERMINAL);
    expect(chats.chats[0].level).toBe('ask');
    chats.stop();
  });

  it('lists again when the link comes back, and a host that cannot answer lists nothing', async () => {
    let calls = 0;
    const t = fakeTransport({ 'acp:permissions': () => (++calls === 1 ? ok({ chats: [chat()] }) : { ok: false, error: new RpcError('backend', 'acp:permissions', 'c', 'old') }) });
    const chats = createAgentChats(t.transport);
    chats.start();
    await settle();
    expect(chats.chats).toHaveLength(1);
    t.link('connected', true);
    await settle();
    expect(calls).toBe(2);
    expect(chats.chats).toHaveLength(0);
    chats.stop();
  });
});
