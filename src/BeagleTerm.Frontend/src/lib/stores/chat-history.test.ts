/**
 * One record, however it is read: live with the pieces of a text, replayed after a reload, or page by page. The same
 * messages, under the same ids, with the same times, in the same order.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { tryRequest } = vi.hoisted(() => ({ tryRequest: vi.fn() }));
// The server's `flushSync`, which a test without a window gets, does nothing: not even what it is given.
vi.mock('svelte', async (original) => ({ ...(await original<typeof import('svelte')>()), flushSync: (show?: () => void) => show?.() }));
vi.mock('./rpc', async (original) => ({ ...(await original<typeof import('./rpc')>()), tryRequest }));

import { listenToAcpStream, showOlderAcp } from './acp-stream';
import type { AgentChatLifecycle } from './agent-chat-lifecycle';
import { createAiChatSession, MAX_CHAT_MESSAGES, type AiChatSession, type ChatMessage } from './ai-chat.svelte';
import { addOlderPage, createPageSession, pageOpened } from './chat-history';
import { createClaudeStream } from './claude-stream';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import { createClaudeOutputParser } from '$lib/utils/claude-pty';

const at = (s: number) => new Date(Date.UTC(2026, 11, 30, 10, 0, s)).toISOString();
const stamp = (n: number) => ({ type: 'beagleterm_stamp', id: `s${n}`, at: at(n) });
const prompt = (n: number, text: string) => ({
  type: 'user', message: { role: 'user', content: text }, beagleterm_seed: true, uuid: `u${n}`, timestamp: at(n)
});
const says = (id: string, ...content: object[]) => ({ type: 'assistant', message: { id, role: 'assistant', content, stop_reason: 'end_turn' } });
const text = (t: string) => ({ type: 'text', text: t });
const result = (id: string, content: string) => ({ type: 'user', message: { role: 'user', content: [{ type: 'tool_result', tool_use_id: id, content }] } });
const done = { type: 'result', subtype: 'success', usage: { input_tokens: 1, output_tokens: 2 } };

/** A turn as the host records it, and the pieces only a live window gets. */
function turn(n: number) {
  const id = `m${n}`;
  const base = n * 10;
  return [
    prompt(base, `prompt ${n}`),
    stamp(base + 1),
    says(id, { type: 'thinking', thinking: 'Hm.' }),
    { piece: true, type: 'stream_event', event: { type: 'message_start', message: { id: `${id}b` } } },
    { piece: true, type: 'stream_event', event: { type: 'content_block_start', content_block: { type: 'text' } } },
    { piece: true, type: 'stream_event', event: { type: 'content_block_delta', delta: { type: 'text_delta', text: 'ans' } } },
    stamp(base + 2),
    says(`${id}b`, text(`answer ${n}`)),
    says(`${id}b`, { type: 'tool_use', id: `call${n}`, name: 'Bash', input: { command: 'ls' } }),
    stamp(base + 3),
    result(`call${n}`, `out ${n}`),
    { type: 'system', subtype: 'compact_boundary' },
    done
  ] as { piece?: boolean; [k: string]: unknown }[];
}
const recorded = (lines: { piece?: boolean }[]) => lines.filter((l) => !l.piece);
const bytes = (lines: object[]) => new TextEncoder().encode(lines.map((l) => JSON.stringify(l) + '\n').join(''));
const chunk = (lines: object[]) => btoa(String.fromCharCode(...bytes(lines)));

function claude(replaying: boolean) {
  const session = createAiChatSession();
  const nothing = () => {};
  const parts = {
    link: { replaying, replaysIntoTurn: () => false, send: () => null, cliReady: nothing, turnEnded: nothing },
    prompts: { permissionRequested: nothing, questionRequested: nothing, withdraw: vi.fn(), callsEnded: nothing, turnEnded: nothing },
    controls: { runningModel: null, applyCliPermissionMode: nothing, answered: nothing, noteModel: nothing },
    recovery: { noteConversation: nothing }
  } as unknown as ClaudeChatParts;
  const stream = createClaudeStream({ session } as unknown as ClaudeChatContext, parts);
  const parser = createClaudeOutputParser();
  return { session, parts, stream, hear: (lines: object[]) => { for (const l of lines) stream.parseOutputLines(parser, bytes([l])); } };
}

const seen = (messages: ChatMessage[]) => messages.map((m) => ({
  id: m.id, role: m.role, content: m.content, at: m.timestamp?.toISOString(), ended: 'endedAt' in m ? m.endedAt?.toISOString() : undefined
}));

beforeEach(() => { vi.useFakeTimers({ now: Date.UTC(2027, 0, 1) }); tryRequest.mockReset(); });
afterEach(() => { vi.useRealTimers(); });

describe('/claude', () => {
  it('shows a replayed chat as it stood live: ids, times and order', () => {
    const live = claude(false);
    for (const n of [1, 2]) {
      // This window sent it: on screen before the host says it is on record.
      live.session.messages = [...live.session.messages, { id: `typed${n}`, role: 'user', content: `prompt ${n}`, timestamp: new Date() }];
      live.hear(turn(n));
    }
    const replay = claude(true);
    replay.hear(recorded([...turn(1), ...turn(2)]));

    const named = seen(live.session.messages).map((m) => ({ ...m, id: m.id.replace(/^typed(\d)$/, 'u$10') }));
    expect(named).toEqual(seen(replay.session.messages));
    expect(replay.session.messages.map((m) => m.role)).toEqual(
      ['user', 'thinking', 'assistant', 'tool', 'system', 'user', 'thinking', 'assistant', 'tool', 'system']);
    expect(new Set(replay.session.messages.map((m) => m.id)).size).toBe(10);
    // None has the time of the reload.
    expect(replay.session.messages.every((m) => m.timestamp!.getUTCFullYear() === 2026)).toBe(true);
  });

  it('gives the same chat page by page as in one piece, a call whose result is on the next page included', async () => {
    const all = claude(true);
    const lines = recorded([...turn(1), ...turn(2)]);
    const first = recorded(turn(1)).length;
    all.hear(lines);

    const cut = lines.findIndex((l) => (l as { id?: string }).id === 's23');
    const paged = claude(true);
    paged.session.sessionId = 'p1';
    paged.hear(lines.slice(cut));
    paged.session.olderBefore = 'p100';
    tryRequest
      .mockResolvedValueOnce({ ok: true, value: { page: { id: 'p1', found: true, lines: lines.slice(first, cut).map((l) => chunk([l])), before: 'p50' } } })
      .mockResolvedValueOnce({ ok: true, value: { page: { id: 'p1', found: true, lines: [chunk(lines.slice(0, first))], before: null } } });
    const host = { chat: 'claude' as const, id: 'p1' };
    expect(await addOlderPage(paged.session, host, paged.stream.showOlder)).toBeNull();
    expect(paged.session.olderBefore).toBe('p50');
    expect(await addOlderPage(paged.session, host, paged.stream.showOlder)).toBeNull();
    expect(paged.session.olderBefore).toBeNull();
    expect(tryRequest.mock.calls.map((c) => c[1].before)).toEqual(['p100', 'p50']);

    expect(seen(paged.session.messages)).toEqual(seen(all.session.messages));
  });

  it('shows no time where none was kept', () => {
    const old = claude(true);
    old.hear([{ type: 'beagleterm_stamp', id: 'p7' }, says('m1', text('From before.'))]);
    expect(old.session.messages[0].timestamp).toBeUndefined();
  });

  it('says where the host could not write a part down', () => {
    const { session, stream } = claude(true);
    const parser = createClaudeOutputParser();
    stream.parseOutputLines(parser, new TextEncoder().encode('\n[beagleterm: 40 bytes could not be written here]\n'));
    stream.parseOutputLines(parser, bytes([says('m1', text('After it.'))]));
    expect(session.messages.map((m) => m.content)).toEqual([expect.stringContaining('40 bytes could not be written'), 'After it.']);
  });

  it('takes a prompt as answered that the record says was', () => {
    const replay = claude(true);
    replay.hear([{ type: 'beagleterm_answer', uuid: 'a', timestamp: at(1), request_id: 'r1', behavior: 'allow' }]);
    expect(replay.parts.prompts.withdraw).toHaveBeenCalledWith('r1');
  });
});

describe('/acp', () => {
  const note = (method: string, id: string, s: number, params: object) =>
    JSON.stringify({ jsonrpc: '2.0', method, params: { entry: { id, at: at(s) }, sessionId: 'x', ...params } });
  const turnOf = (n: number) => [
    note('acp.update', `a${n}`, n * 10, { kind: 'user_message_chunk', update: { content: { type: 'text', text: `prompt ${n}` } } }),
    note('acp.delta', `b${n}`, n * 10 + 1, { content: `answer ${n}`, segKey: `${n}:0` }),
    note('acp.delta', `c${n}`, n * 10 + 2, { content: ' and on', segKey: `${n}:0` }),
    note('acp.permissionAutoApproved', `d${n}`, n * 10 + 3, { title: 'ls', level: 'all' }),
    note('acp.idle', `e${n}`, n * 10 + 4, {})
  ];

  it('shows a page under the ids and times of the record, and says where a part is missing', async () => {
    const page = showOlderAcp([...turnOf(1), note('acp.gap', 'g', 19, { lost: 3 }), ...turnOf(2)]);
    expect(seen(page.messages).map((m) => [m.id, m.role, m.at])).toEqual([
      ['a1', 'user', at(10)], ['b1', 'assistant', at(11)], ['d1', 'system', at(13)], ['g', 'system', at(19)],
      ['a2', 'user', at(20)], ['b2', 'assistant', at(21)], ['d2', 'system', at(23)]
    ]);
    expect(page.messages[1].content).toBe('answer 1 and on');
    expect(page.messages[3].content).toContain('3 updates');
  });

  it('gives its own prompt the place the host recorded it at', () => {
    const session = createAiChatSession();
    session.sessionId = 'x';
    const handlers = new Map<string, (p: never) => void>();
    listenToAcpStream(session, { replaying: false, on: (t: string, h: (p: never) => void) => { handlers.set(t, h); return () => {}; } } as unknown as AgentChatLifecycle);
    session.messages = [{ id: 'typed', role: 'user', content: 'Hello', timestamp: new Date() }];
    handlers.get('acp:prompted')!({ sessionId: 'x', content: 'Hello', entry: { id: 'a1', at: at(4) } } as never);
    expect(session.messages).toEqual([{ id: 'typed', role: 'user', content: 'Hello', record: 'a1', timestamp: new Date(at(4)) }]);
  });
});

describe('a long chat', () => {
  const entry = (n: number): ChatMessage => ({ id: `i${n}`, role: 'user', content: 'x', timestamp: new Date(0), ...(n % 2 ? { record: `r${n}` } : {}) });
  const fill = (session: AiChatSession, count: number) => { session.messages = Array.from({ length: count }, (_, n) => entry(n)); };

  it('lets go of its oldest messages where the record can be asked for them', () => {
    const session = createAiChatSession();
    fill(session, MAX_CHAT_MESSAGES + 10);
    expect(session.messages[0].id).toBe('i11');
    expect(session.olderBefore).toBe('er11,r13,r15,r17');
  });

  it('has the result of a call it let go of when the page with the call comes back', () => {
    const session = createAiChatSession();
    const call = (id: string, ended: number): ChatMessage =>
      ({ id, role: 'tool', content: 'ok', name: 'Bash', input: {}, size: 0, state: 'done', timestamp: new Date(1), endedAt: new Date(ended) });
    const later = Array.from({ length: MAX_CHAT_MESSAGES }, (_, n): ChatMessage => ({ id: `m${n}`, role: 'user', content: 'x', record: `m${n}`, timestamp: new Date(10) }));
    session.messages = [call('before', 5), call('behind', 20), ...later];
    expect(session.messages[0].id).toBe('m0');

    const page = createPageSession();
    page.messages = [call('before', 5), { ...call('behind', 20), content: '', state: 'interrupted', endedAt: undefined } as ChatMessage];
    session.addOlder(page, null);
    expect(session.messages.slice(0, 2)).toMatchObject([{ id: 'before', state: 'done' }, { id: 'behind', state: 'done', content: 'ok' }]);
  });

  it('keeps everything while the reader is up in it', () => {
    const session = createAiChatSession();
    session.readingOlder = true;
    fill(session, MAX_CHAT_MESSAGES + 10);
    expect(session.messages).toHaveLength(MAX_CHAT_MESSAGES + 10);
  });

  it('keeps its place when a page could not be read, and takes no page of another cut', async () => {
    const session = createAiChatSession();
    session.olderBefore = 'p9';
    tryRequest.mockResolvedValueOnce({ ok: false, error: new Error('The link is down.') });
    expect(await addOlderPage(session, { chat: 'acp', id: 'x' }, showOlderAcp)).toBe('The link is down.');
    expect(session.olderBefore).toBe('p9');
    tryRequest.mockImplementationOnce(async () => {
      session.olderBefore = 'er11';
      return { ok: true, value: { page: { found: true, lines: [], before: null } } };
    });
    expect(await addOlderPage(session, { chat: 'acp', id: 'x' }, showOlderAcp)).toBeNull();
    expect(session.olderBefore).toBe('er11');
  });
});

describe('the counts of a chat that opens with its newest page', () => {
  const host = { chat: 'claude' as const, id: 'p1' };

  it('are of the whole chat, and are taken once', async () => {
    const session = createAiChatSession();
    session.sessionId = 'p1';
    session.stats.recordPast({ turns: 2, toolCalls: 1, inputTokens: 5, outputTokens: 6, workingMs: 1000, costUsd: 3 });
    tryRequest.mockResolvedValue({ ok: true, value: { page: { found: true, totals: { turns: 40, toolCalls: 7, inputTokens: 10, outputTokens: 20, workingMs: 5000, costUsd: 2 } } } });
    pageOpened(session, host, { before: 'p9' });
    await vi.waitFor(() => expect(session.stats.turns).toBe(42));
    expect(tryRequest).toHaveBeenCalledExactlyOnceWith('chat:history', { chatId: 'p1', chat: 'claude', before: 'p9', totals: true });
    expect([session.stats.toolCalls, session.stats.inputTokens, session.stats.outputTokens]).toEqual([8, 15, 26]);
    expect(session.stats.costUsd, 'a running total: the newer one').toBe(3);
    expect(session.olderBefore).toBe('p9');
  });

  it('are not asked for when the page is the whole chat', () => {
    const session = createAiChatSession();
    pageOpened(session, host, {});
    expect(session.olderBefore).toBeNull();
    expect(tryRequest).not.toHaveBeenCalled();
  });

  it('are left out when the session shows another chat by then', async () => {
    const session = createAiChatSession();
    session.sessionId = 'p1';
    let answer = (_: unknown) => {};
    tryRequest.mockReturnValue(new Promise((resolve) => { answer = resolve; }));
    pageOpened(session, host, { before: 'p9' });
    session.sessionId = 'p2';
    answer({ ok: true, value: { page: { found: true, totals: { turns: 40 } } } });
    await Promise.resolve();
    await Promise.resolve();
    expect(session.stats.turns).toBe(0);
  });
});
