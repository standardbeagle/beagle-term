import { describe, it, expect, vi } from 'vitest';
import type { RpcOutcome } from '$lib/stores/rpc';
import { RpcError } from '$lib/stores/rpc';
import type { MobileTransport } from './transport';
import type { Approvals } from './approvals';
import { createMobileInbox } from './mobile-inbox.svelte';
import { choiceLabel, endedWords, parsePrompt, promptIdOf, PROMPT_KEY_PREFIX } from './console-prompt';

/**
 * A PowerShell console prompt answered from the phone (docs/design/shared-attention.md, "Console prompts"): found by
 * its host notice, read by id, answered over the socket when plain and only through Face ID when a secret, and a
 * lost race reads as where it was answered — never an error.
 */

const PROMPT_ID = '0123456789abcdef0123456789abcdef';
const NOW = Date.parse('2026-12-11T12:00:00Z');

const notice = (over: Record<string, unknown> = {}) => ({
  id: 'n-prompt',
  projectKey: 'host:',
  projectName: 'box',
  scope: 'host',
  demand: 'blocked',
  kind: 'update',
  severity: 'info',
  category: 'beagleterm.server',
  key: PROMPT_KEY_PREFIX + PROMPT_ID,
  title: 'PowerShell is waiting for input',
  body: 'A command … is asking “name”.',
  state: 'open',
  createdAt: new Date(NOW - 20_000).toISOString(),
  updatedAt: new Date(NOW - 20_000).toISOString(),
  from: { processId: null, name: 'BeagleTerm', agent: null },
  ...over
});

const wirePrompt = (over: Record<string, unknown> = {}) => ({
  promptId: PROMPT_ID,
  kind: 'fields',
  caption: null,
  message: 'name',
  fields: [{ name: 'name', label: 'name', secure: false, helpMessage: null, defaultValue: 'ada', isList: false }],
  choices: null,
  defaultChoices: null,
  multipleChoice: false,
  sensitive: false,
  ...over
});

type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown>;

function fakeTransport(handlers: Record<string, Handler>, scopes = ['observe', 'respond', 'terminal']) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: MobileTransport = {
    name: 'paired',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => scopes,
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      const h = handlers[method];
      return (h ? h(payload) : { ok: false, error: new RpcError('backend', method, 'c', `no handler for ${method}`) }) as RpcOutcome<T>;
    },
    on: <T,>(type: string, handler: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(handler as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(handler as (p: unknown) => void);
    },
    onLink: () => () => {},
    linkStatus: () => 'connected'
  };
  return { transport, sent, emit: (type: string, p: unknown) => subs.get(type)?.forEach((h) => h(p)) };
}

const ok = <T,>(value: T): RpcOutcome<T> => ({ ok: true, value });
const settle = () => new Promise((r) => setTimeout(r, 0));

async function started(handlers: Record<string, Handler>, approvals?: Pick<Approvals, 'answer' | 'answerPrompt'>) {
  const t = fakeTransport({ 'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [notice()] }), ...handlers });
  const store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false, approvals });
  store.start();
  await settle();
  return { ...t, store };
}

describe('console prompts on the phone', () => {
  it('a prompt is named by its host notice, never by a terminal’s post or another key', () => {
    expect(promptIdOf(notice() as never)).toBe(PROMPT_ID);
    expect(promptIdOf(notice({ from: { processId: 'p-1', name: null, agent: null } }) as never)).toBeNull();
    expect(promptIdOf(notice({ category: 'agent' }) as never)).toBeNull();
    expect(promptIdOf(notice({ key: PROMPT_KEY_PREFIX + '../x' }) as never)).toBeNull();
  });

  it('a masked field or a credential is a secret even when the reply forgets to say so, and never carries a default', () => {
    const p = parsePrompt(wirePrompt({ sensitive: undefined, fields: [{ name: 't', label: 't', secure: true, defaultValue: 'leak' }] }))!;
    expect(p.sensitive).toBe(true);
    expect(p.fields[0].defaultValue).toBeNull();
    expect(parsePrompt(wirePrompt({ kind: 'credential', fields: [] }))!.sensitive).toBe(true);
    expect(parsePrompt(wirePrompt())!.sensitive).toBe(false);
    expect(choiceLabel('&Yes to All')).toBe('Yes to All');
    expect(endedWords({ outcome: 'answered', on: 'desktop' })).toBe('Answered on the desktop.');
  });

  it('is listed among the console prompts, and a plain answer goes over the socket to the notice’s host', async () => {
    const { store, sent } = await started({
      'prompt:get': () => ok({ prompt: wirePrompt() }),
      'prompt:answer': () => ok({ answered: true })
    });
    const [p] = store.consolePrompts;
    expect(p.id).toBe('n-prompt');
    const got = await store.promptGet(p);
    expect(got.prompt?.message).toBe('name');
    expect(await store.answerPrompt(p, got.prompt!, { values: { name: 'grace' } })).toBeNull();
    const answer = sent.find((s) => s.method === 'prompt:answer')!;
    expect(answer.payload).toEqual({ sessionManagerId: 'sm-1', promptId: PROMPT_ID, values: { name: 'grace' } });
    store.stop();
  });

  it('a secret goes only through Face ID, never down the socket', async () => {
    const answerPrompt = vi.fn<Approvals['answerPrompt']>(async () => null);
    const { store, sent } = await started(
      { 'prompt:get': () => ok({ prompt: wirePrompt({ fields: [{ name: 'token', label: 'token', secure: true }], sensitive: true }) }) },
      { answer: async () => null, answerPrompt }
    );
    const [p] = store.consolePrompts;
    const { prompt } = await store.promptGet(p);
    expect(await store.answerPrompt(p, prompt!, { values: { token: 's3cret' } })).toBeNull();
    expect(answerPrompt).toHaveBeenCalledWith({ promptId: PROMPT_ID, via: null }, { values: { token: 's3cret' } });
    expect(sent.some((s) => s.method === 'prompt:answer')).toBe(false);
    expect(JSON.stringify(sent)).not.toContain('s3cret');
    store.stop();
  });

  it('a secret on a page that cannot verify (the dev server) is refused here, and nothing is sent', async () => {
    const { store, sent } = await started({
      'prompt:get': () => ok({ prompt: wirePrompt({ kind: 'credential', fields: [{ name: 'password', label: 'Password', secure: true }] }) })
    });
    const [p] = store.consolePrompts;
    const { prompt } = await store.promptGet(p);
    expect(await store.answerPrompt(p, prompt!, { values: { password: 'pw' } })).toMatch(/your computer/);
    expect(sent.some((s) => s.method === 'prompt:answer')).toBe(false);
    // A cancel carries no value: it needs no verification.
    sent.length = 0;
    await store.answerPrompt(p, prompt!, 'cancel');
    expect(sent.find((s) => s.method === 'prompt:answer')?.payload).toEqual({ sessionManagerId: 'sm-1', promptId: PROMPT_ID, cancel: true });
    store.stop();
  });

  it('a lost race says where it was answered, as no error, and the notice leaving takes the card away', async () => {
    const { store, emit } = await started({
      'prompt:get': () => ok({ prompt: wirePrompt() }),
      'prompt:answer': () => ({
        ok: false,
        error: new RpcError('backend', 'prompt:answer', 'c', 'Already answered on the desktop', { code: 'answered', on: 'desktop' })
      })
    });
    const [p] = store.consolePrompts;
    const { prompt } = await store.promptGet(p);
    expect(await store.answerPrompt(p, prompt!, { values: { name: 'x' } })).toBeNull();
    const status = store.rowStatus(`post:${p.id}`);
    expect(status?.error).toBeNull();
    expect(status?.settled).toBe('Already answered on the desktop');

    emit('post:removed', { sessionManagerId: 'sm-1', ids: [p.id], reason: 'withdrawn' });
    expect(store.consolePrompts).toEqual([]);
    store.stop();
  });

  it('without Full terminal the refusal says how to turn it on', async () => {
    const { store } = await started({
      'prompt:get': () => ok({ prompt: wirePrompt() }),
      'prompt:answer': () => ({ ok: false, error: new RpcError('backend', 'prompt:answer', 'c', 'Not allowed', { code: 'scope' }) })
    });
    const [p] = store.consolePrompts;
    const { prompt } = await store.promptGet(p);
    expect(await store.answerPrompt(p, prompt!, { values: { name: 'x' } })).toMatch(/Full terminal/);
    store.stop();
  });
});
