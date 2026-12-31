import { afterEach, describe, expect, it } from 'vitest';
import { RpcError, type RpcFailureCode, type RpcOutcome } from '$lib/stores/rpc';
import { LINK_DOWN_CODE } from '$lib/stores/late-delivery';
import type { MobileTransport } from './transport';
import { createChatView, type ChatView } from './chat-view.svelte';

type Settle = (o: RpcOutcome<never>) => void;

/** A host whose every reply the test gives itself, in the order it wants. */
function host() {
  const open: { method: string; payload: Record<string, unknown>; settle: Settle }[] = [];
  const sent: { method: string; payload: Record<string, unknown> }[] = [];
  let onEvent: (p: unknown) => void = () => {};
  let onLink: (status: 'connected' | 'disconnected', reconnected: boolean) => void = () => {};
  let watches = 0;
  const transport = {
    request: (method: string, payload: Record<string, unknown>) => {
      sent.push({ method, payload });
      return new Promise((resolve) => open.push({ method, payload, settle: resolve as Settle }));
    },
    on: (_type: string, h: (p: unknown) => void) => ((onEvent = h), () => {}),
    onLink: (h: typeof onLink) => ((onLink = h), () => {})
  } as unknown as Pick<MobileTransport, 'request' | 'on' | 'onLink'>;
  const settle = async (method: string, outcome: unknown) => {
    const i = open.findIndex((r) => r.method === method);
    expect(i, `${method} is out`).toBeGreaterThanOrEqual(0);
    open.splice(i, 1)[0].settle(outcome as RpcOutcome<never>);
    await new Promise<void>((r) => queueMicrotask(() => queueMicrotask(() => r())));
  };
  return {
    transport,
    prompts: () => sent.filter((s) => s.method === 'chat:prompt').map((s) => s.payload),
    answers: () => sent.filter((s) => s.method === 'chat:answer').map((s) => s.payload),
    out: (method: string) => open.filter((r) => r.method === method).length,
    ok: (method: string, value: unknown = {}) => settle(method, { ok: true, value }),
    fail: (method: string, code: RpcFailureCode, payload?: unknown) =>
      settle(method, { ok: false, error: new RpcError(code, method, 'c', 'no answer', payload) }),
    /** Answers the watch that is out, and replays `history` to its end. */
    async replays(history: [string, Record<string, unknown>][], statement: Record<string, unknown> = {}) {
      await this.ok('chat:watch', { watchId: `w-${++watches}`, agent: 'codex' });
      for (const [method, params] of history) this.emit(method, params);
      this.emit('acp.attached', { busy: false, pendingPermissionIds: [], ...statement });
    },
    emit: (method: string, params: Record<string, unknown> = {}) =>
      onEvent({ watchId: `w-${watches}`, chatId: 'chat-1', event: { method, params: { sessionId: 'chat-1', ...params } } }),
    link: (up: boolean) => onLink(up ? 'connected' : 'disconnected', up)
  };
}

const said = (text: string, promptId?: string): [string, Record<string, unknown>] =>
  ['acp.update', { kind: 'user_message_chunk', update: { content: { type: 'text', text } }, ...(promptId ? { promptId } : {}) }];
const asks = (requestId: string): [string, Record<string, unknown>] =>
  ['acp.permissionRequest', { request: JSON.stringify({ requestId, toolCall: { title: `Run ${requestId}` }, options: [{ optionId: 'allow' }] }) }];

let view: ChatView | null = null;
afterEach(() => {
  view?.stop();
  view = null;
});

async function opened(h: ReturnType<typeof host>, busy = false): Promise<ChatView> {
  view = createChatView(h.transport, { chatId: 'chat-1', via: null, agent: 'codex' });
  view.start();
  await h.replays([], { busy });
  return view;
}

describe('a prompt whose reply was lost', () => {
  it('is not sent again when the host has it', async () => {
    const h = host();
    const v = await opened(h);
    void v.prompt('deploy it');
    await h.fail('chat:prompt', 'disconnected');
    h.link(true);
    const [first] = h.prompts();
    await h.replays([said('deploy it', first.promptId as string), ['acp.idle', {}]]);
    h.emit('acp.idle');
    expect(h.prompts()).toHaveLength(1);
    expect(v.chat.queue).toEqual([]);
    expect(v.chat.items.filter((i) => i.type === 'user')).toHaveLength(1);
  });

  it('is sent again under its id when the host’s record no longer shows it, and the host’s word ends it', async () => {
    const h = host();
    const v = await opened(h);
    void v.prompt('deploy it');
    await h.fail('chat:prompt', 'disconnected');
    h.link(true);
    // Its own line has left the record; the one there with the same words is another window's.
    await h.replays([said('deploy it'), ['acp.idle', {}]]);
    const [first, again] = h.prompts();
    expect(again.promptId).toBe(first.promptId);
    void v.prompt('and then rest');
    await h.ok('chat:prompt', { already: true, busy: false });
    // No turn began for it, so nothing will say that one ended: the next prompt goes at once.
    expect(h.prompts().map((p) => p.content)).toEqual(['deploy it', 'deploy it', 'and then rest']);
    expect(v.chat.queue).toEqual([]);
  });

  it('waits behind the turn the host says is running', async () => {
    const h = host();
    const v = await opened(h);
    void v.prompt('deploy it');
    await h.fail('chat:prompt', 'timeout');
    h.emit('acp.idle');
    void v.prompt('and then rest');
    await h.ok('chat:prompt', { already: true, busy: true });
    expect(h.prompts()).toHaveLength(2);
    h.emit('acp.idle');
    expect(h.prompts().map((p) => p.content)).toEqual(['deploy it', 'deploy it', 'and then rest']);
  });

  it('is sent, once, when the host never got it', async () => {
    const h = host();
    const v = await opened(h);
    void v.prompt('deploy it');
    await h.fail('chat:prompt', 'disconnected');
    h.link(true);
    await h.replays([said('hello', 'p-other')]);
    expect(h.prompts().map((p) => p.content)).toEqual(['deploy it', 'deploy it']);
    expect(h.prompts()[1].promptId).toBe(h.prompts()[0].promptId);
    await h.ok('chat:prompt');
    expect(v.chat.queue).toEqual([]);
  });

  it('leaves the queue when the host tells it, also after its reply was given up', async () => {
    const h = host();
    const v = await opened(h);
    void v.prompt('deploy it');
    await h.fail('chat:prompt', 'timeout');
    expect(v.chat.queue).toMatchObject([{ text: 'deploy it' }]);
    h.emit('acp.prompted', { content: 'deploy it', promptId: h.prompts()[0].promptId });
    h.emit('acp.idle');
    expect(h.prompts()).toHaveLength(1);
    expect(v.chat.queue).toEqual([]);
  });

  it('waits its turn as before when it was never sent, or was refused', async () => {
    for (const refusal of [{ code: LINK_DOWN_CODE }, { code: 'busy' }]) {
      const h = host();
      const v = await opened(h);
      void v.prompt('deploy it');
      await h.fail('chat:prompt', refusal.code === LINK_DOWN_CODE ? 'disconnected' : 'backend', refusal);
      expect(v.chat.queue).toMatchObject([{ text: 'deploy it' }]);
      v.stop();
    }
  });
});

describe('two approvals asked at once', () => {
  it('come one after the other, each answer going to its own request', async () => {
    const h = host();
    const v = await opened(h, true);
    h.emit(...asks('q1'));
    h.emit(...asks('q2'));
    for (const id of ['q1', 'q2']) {
      expect(v.chat.question).toMatchObject({ requestId: id });
      void v.answer(`allow-${id}`);
      await h.ok('chat:answer');
      h.emit('acp.permissionResolved', { requestId: id });
    }
    expect(h.answers()).toMatchObject([{ questionId: 'q1', optionId: 'allow-q1' }, { questionId: 'q2', optionId: 'allow-q2' }]);
    expect(v.chat.question).toBeNull();
  });
});

describe('an answer that is refused late', () => {
  it('does not put its question back over the one the agent asks now', async () => {
    const h = host();
    const v = await opened(h, true);
    h.emit(...asks('q1'));
    void v.answer('allow');
    h.emit('acp.permissionResolved', { requestId: 'q1' });
    h.emit(...asks('q2'));
    await h.fail('chat:answer', 'backend', { code: 'not-found' });
    expect(v.chat.question).toMatchObject({ requestId: 'q2' });
    expect(v.chat.question?.failure).toBeUndefined();
  });

  it('does not put back a question another window answered, or a turn that ended took with it', async () => {
    for (const [method, params] of [['acp.permissionResolved', { requestId: 'q1' }], ['acp.idle', {}]] as const) {
      const h = host();
      const v = await opened(h, true);
      h.emit(...asks('q1'));
      void v.answer('allow');
      h.emit(method, params);
      await h.fail('chat:answer', 'backend', { code: 'not-found' });
      expect(v.chat.question).toBeNull();
      v.stop();
    }
  });

  it('puts back one that still waits, and says why; also over a chat read anew', async () => {
    const h = host();
    const v = await opened(h, true);
    h.emit(...asks('q1'));
    void v.answer('allow');
    await h.fail('chat:answer', 'backend', { code: 'x' });
    expect(v.chat.question).toMatchObject({ requestId: 'q1', failure: 'no answer' });

    void v.answer('allow');
    h.link(true);
    await h.replays([asks('q1')], { busy: true, pendingPermissionIds: ['q1'] });
    await h.fail('chat:answer', 'disconnected');
    expect(v.chat.question).toMatchObject({ requestId: 'q1', failure: 'no answer' });
  });
});
