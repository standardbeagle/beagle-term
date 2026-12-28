// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL view; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import { RpcError, type RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import ChatView from './ChatView.svelte';

type Sent = { method: string; payload: Record<string, unknown> };

function fakeTransport(refuse: Record<string, string> = {}) {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const sent: Sent[] = [];
  const reply: Record<string, unknown> = {};
  const transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'> = {
    request: async <T,>(method: string, payload?: unknown): Promise<RpcOutcome<T>> => {
      sent.push({ method, payload: (payload ?? {}) as Record<string, unknown> });
      if (refuse[method])
        return { ok: false, error: new RpcError('backend', method, 'c', 'refused', { code: refuse[method] }) } as RpcOutcome<T>;
      if (method === 'chat:watch') return { ok: true, value: { watchId: 'w-1', agent: 'codex' } as T };
      return { ok: true, value: (reply[method] ?? {}) as T };
    },
    on: <T,>(type: string, h: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(h as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(h as (p: unknown) => void);
    },
    onLink: () => () => {}
  };
  const emit = (method: string, params: Record<string, unknown> = {}, watchId = 'w-1') =>
    subs.get('chat:event')?.forEach((h) => h({ watchId, chatId: 'chat-1', event: { method, params: { sessionId: 'chat-1', ...params } } }));
  return { transport, sent, emit, reply };
}

let mounted: Record<string, unknown> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

async function render(t: ReturnType<typeof fakeTransport>, props: Record<string, unknown> = {}) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ChatView as never, {
    target: host,
    props: { transport: t.transport, target: { chatId: 'chat-1', via: 'host:wsl', agent: 'codex' }, where: 'web', onclose: () => {}, ...props }
  }) as Record<string, unknown>;
  await vi.waitFor(() => expect(t.sent.map((s) => s.method)).toContain('chat:watch'));
  await tick();
  return host;
}

const $ = (host: HTMLElement, id: string) => host.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const $$ = (host: HTMLElement, id: string) => [...host.querySelectorAll(`[data-testid="${id}"]`)] as HTMLElement[];

async function type(host: HTMLElement, text: string) {
  const input = $(host, 'chat-input') as HTMLTextAreaElement;
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await tick();
  ($(host, 'chat-send') as HTMLButtonElement).click();
  await vi.waitFor(() => tick());
}

describe('the phone’s agent chat', () => {
  it('watches the chat on its host, replays it, then streams live; other watches’ events are not its', async () => {
    const t = fakeTransport();
    const host = await render(t);
    expect(t.sent[0]).toEqual({ method: 'chat:watch', payload: { chatId: 'chat-1', sessionManagerId: 'host:wsl' } });
    t.emit('acp.prompted', { content: 'earlier question', promptId: 'old' });
    t.emit('acp.delta', { content: 'earlier answer' });
    t.emit('acp.idle');
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [] });
    t.emit('acp.delta', { content: 'not mine' }, 'w-other');
    await tick();
    expect($$(host, 'chat-user-message').map((e) => e.textContent)).toEqual(['earlier question']);
    expect($$(host, 'chat-assistant-message').map((e) => e.textContent)).toEqual(['earlier answer']);
    expect($(host, 'chat-view')?.getAttribute('data-state')).toBe('ready');
    expect($(host, 'chat-view')?.querySelector('h2')?.textContent).toBe('Codex · web');

    t.emit('acp.turnBegan');
    t.emit('acp.delta', { content: 'Stre' });
    t.emit('acp.delta', { content: 'aming' });
    await tick();
    const live = $$(host, 'chat-assistant-message').at(-1)!;
    expect(live.textContent).toBe('Streaming');
    expect(live.hasAttribute('data-streaming')).toBe(true);
    expect($(host, 'chat-view')?.getAttribute('data-state')).toBe('working');
  });

  it('sends a prompt as the user, queues one while the turn runs, and sends it when the turn ends', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [] });
    await tick();
    await type(host, 'first');
    const prompt = t.sent.find((s) => s.method === 'chat:prompt')!;
    expect(prompt.payload).toMatchObject({ chatId: 'chat-1', content: 'first', sessionManagerId: 'host:wsl' });
    expect(typeof prompt.payload.promptId).toBe('string');
    // The daemon's echo of the phone's own prompt is not shown twice.
    t.emit('acp.prompted', { content: 'first', promptId: prompt.payload.promptId });
    t.emit('acp.turnBegan');
    await tick();
    expect($$(host, 'chat-user-message')).toHaveLength(1);

    expect($(host, 'chat-send')?.textContent?.trim()).toBe('Queue');
    await type(host, 'second');
    expect(t.sent.filter((s) => s.method === 'chat:prompt')).toHaveLength(1);
    expect($$(host, 'chat-queued').map((e) => e.textContent)).toEqual([expect.stringContaining('second')]);

    t.emit('acp.idle');
    await vi.waitFor(() => expect(t.sent.filter((s) => s.method === 'chat:prompt')).toHaveLength(2));
    expect(t.sent.filter((s) => s.method === 'chat:prompt')[1].payload.content).toBe('second');
    await tick();
    expect($$(host, 'chat-queued')).toHaveLength(0);
  });

  it('Stop cancels the running turn', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: true, pendingPermissionIds: [] });
    await tick();
    ($(host, 'chat-stop') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(t.sent.map((s) => s.method)).toContain('chat:cancel'));
    expect(t.sent.find((s) => s.method === 'chat:cancel')!.payload).toEqual({ chatId: 'chat-1', sessionManagerId: 'host:wsl' });
  });

  it('answers a permission request inline, and drops it when another window answers first', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: true, pendingPermissionIds: [] });
    const request = (id: string) => JSON.stringify({ requestId: id, toolCall: { title: 'Run rm -rf build' },
      options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }, { optionId: 'deny', name: 'Deny', kind: 'reject_once' }] });
    t.emit('acp.permissionRequest', { request: request('r1') });
    await tick();
    expect($(host, 'chat-view')?.getAttribute('data-state')).toBe('needs-input');
    expect($(host, 'chat-question')?.textContent).toContain('Run rm -rf build');
    ($$(host, 'chat-permission-option')[0] as HTMLButtonElement).click();
    await vi.waitFor(() => expect(t.sent.map((s) => s.method)).toContain('chat:answer'));
    expect(t.sent.find((s) => s.method === 'chat:answer')!.payload).toEqual({ chatId: 'chat-1', questionId: 'r1', optionId: 'allow', sessionManagerId: 'host:wsl' });
    await tick();
    expect($(host, 'chat-question')).toBeNull();

    t.emit('acp.permissionRequest', { request: request('r2') });
    await tick();
    expect($(host, 'chat-question')).not.toBeNull();
    t.emit('acp.permissionResolved', { requestId: 'r2', optionId: 'deny' });
    await tick();
    expect($(host, 'chat-question')).toBeNull();
  });

  it('changes a setting the agent offers', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [] });
    t.emit('acp.configOptions', { options: [{ id: 'model', name: 'Model', type: 'select', currentValue: 'a', options: [{ value: 'a', name: 'Model A' }, { value: 'b', name: 'Model B' }] }] });
    await tick();
    ($(host, 'chat-settings-toggle') as HTMLButtonElement).click();
    await tick();
    const select = $(host, 'chat-setting-model') as HTMLSelectElement;
    select.value = 'b';
    select.dispatchEvent(new Event('change', { bubbles: true }));
    await vi.waitFor(() => expect(t.sent.map((s) => s.method)).toContain('chat:setOption'));
    expect(t.sent.find((s) => s.method === 'chat:setOption')!.payload).toMatchObject({ chatId: 'chat-1', optionId: 'model', value: 'b' });
  });

  it('an ended chat reads back and offers Resume; a refused watch says why', async () => {
    const t = fakeTransport();
    let resumed = 0;
    const host = await render(t, { onresume: async () => { resumed++; return null; } });
    t.emit('acp.attached', { recovered: true, exited: true });
    await tick();
    expect($(host, 'chat-ended')?.textContent).toContain('before restart');
    expect($(host, 'chat-input')).toBeNull();
    ($(host, 'chat-resume') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(resumed).toBe(1));

    unmount(mounted!);
    mounted = null;
    document.body.innerHTML = '';
    const off = fakeTransport({ 'chat:watch': 'chats' });
    const refused = await render(off);
    await vi.waitFor(() => expect($(refused, 'chat-watch-error')?.textContent).toContain('Agent chats'));
  });

  it('shows a command the agent runs: reads its output once the history is in, stops it, and keeps how it ended', async () => {
    const t = fakeTransport();
    const host = await render(t);
    const reads = () => t.sent.filter((s) => s.method === 'chat:terminalRead');
    t.emit('acp.terminal', { terminalId: 't1', state: 'running', command: 'npm test' });
    await tick();
    expect(reads(), 'read a terminal the replay only mentions').toHaveLength(0);

    t.reply['chat:terminalRead'] = { terminal: { terminalId: 't1', state: 'running', screen: 'tick-1' } };
    t.emit('acp.attached', { busy: true, pendingPermissionIds: [], terminals: [{ terminalId: 't1', state: 'running' }] });
    await vi.waitFor(() => expect($(host, 'chat-terminal-output')?.textContent).toBe('tick-1'));
    expect(reads()[0].payload).toEqual({ chatId: 'chat-1', terminalId: 't1', sessionManagerId: 'host:wsl' });
    expect($(host, 'chat-view')?.getAttribute('data-state')).toBe('working');

    $(host, 'chat-terminal-stop')!.click();
    await vi.waitFor(() => expect(t.sent.at(-1)).toEqual({ method: 'chat:terminalStop', payload: { chatId: 'chat-1', terminalId: 't1', sessionManagerId: 'host:wsl' } }));
    t.emit('acp.terminal', { terminalId: 't1', state: 'exited', signal: 'SIGHUP', screen: 'tick-9' });
    await tick();
    expect($(host, 'chat-terminal-stop')).toBeNull();
    expect($(host, 'chat-terminal-status')?.textContent).toBe('stopped (SIGHUP)');
    expect($(host, 'chat-terminal-output')?.textContent, 'the output the user was reading folded away').toBe('tick-9');
  });

  it('folds a command that ended before the chat was opened, and opens it on a tap', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.terminal', { terminalId: 't1', state: 'running', command: 'ls' });
    t.emit('acp.terminal', { terminalId: 't1', state: 'exited', exitCode: 0, screen: 'a b' });
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [], terminals: [] });
    await tick();
    expect($(host, 'chat-terminal-output')).toBeNull();
    $(host, 'chat-terminal-toggle')!.click();
    await tick();
    expect($(host, 'chat-terminal-output')?.textContent).toBe('a b');
    expect(t.sent.some((s) => s.method === 'chat:terminalRead')).toBe(false);
  });

  it('names the running tool after the count, with its separators whole', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: true, pendingPermissionIds: [] });
    t.emit('acp.toolStart', { toolCallId: 'a', toolName: 'Read x' });
    await tick();
    expect($(host, 'chat-tools-toggle')?.textContent).toContain('1 tool call · Read x');
  });

  it('badges Allow all, follows the level, and puts each automatic approval in the conversation', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [], permission: 'allow-all' });
    await tick();
    expect($(host, 'chat-allow-all')).not.toBeNull();
    t.emit('acp.permissionAutoApproved', { requestId: 'r1', title: 'Run npm test', optionName: 'Allow', level: 'allow-all' });
    await tick();
    expect(host.textContent).toContain('Approved automatically (Allow all): Run npm test — “Allow”');
    t.emit('acp.permissionLevel', { level: 'ask' });
    await tick();
    expect($(host, 'chat-allow-all')).toBeNull();
  });

  it('says when the agent’s own mode may not ask', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.configOptions', { options: [], skipsQuestions: 'Full access' });
    await tick();
    expect($(host, 'chat-mode-warning')?.textContent).toContain('Full access');
  });

  it('shows what BeagleTerm’s review allowed, and why it asks about the rest', async () => {
    const t = fakeTransport();
    const host = await render(t);
    t.emit('acp.attached', { busy: true, pendingPermissionIds: [], permission: 'review' });
    t.emit('acp.permissionAutoApproved', { requestId: 'r1', title: 'Look', level: 'review', reason: 'looks at the project', subject: 'git status' });
    t.emit('acp.permissionRequest', { request: { requestId: 'r2', toolCall: { title: 'Safe, trust me' },
      review: { reason: 'pushes to a remote repository', risky: true, subject: 'git push' }, options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }] } });
    await tick();
    expect(host.textContent).toContain('Allowed by BeagleTerm: looks at the project — git status');
    expect($(host, 'chat-question')?.textContent).toContain('git push');
    expect($(host, 'chat-question')?.textContent).not.toContain('trust me');
    expect($(host, 'chat-review-reason')?.textContent).toContain('pushes to a remote repository');
  });
});

describe('the phone chat’s box while a prompt is on its way', () => {
  it('keeps what was typed since, and does not send the prompt twice', async () => {
    const t = fakeTransport();
    let answer!: () => void;
    const held = new Promise<void>((r) => (answer = r));
    const request = t.transport.request;
    t.transport.request = async <T,>(method: string, payload?: Record<string, unknown>) => {
      const reply = request<T>(method, payload);
      if (method === 'chat:prompt') await held;
      return reply;
    };
    const host = await render(t);
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [] });
    await tick();
    const input = $(host, 'chat-input') as HTMLTextAreaElement;
    await type(host, 'first');
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, bubbles: true }));
    await tick();
    input.value = 'second thought';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    answer();
    await vi.waitFor(() => expect(($(host, 'chat-send') as HTMLButtonElement).disabled).toBe(false));
    expect(input.value).toBe('second thought');
    expect($$(host, 'chat-queued')).toHaveLength(0);
    expect(t.sent.filter((s) => s.method === 'chat:prompt')).toHaveLength(1);
  });
});

describe('a prompt the host refused', () => {
  it('waits in the queue and not in the box as well; Send tries it again', async () => {
    const refuse: Record<string, string> = { 'chat:prompt': 'forbidden' };
    const t = fakeTransport(refuse);
    const host = await render(t);
    t.emit('acp.attached', { busy: false, pendingPermissionIds: [] });
    await tick();
    await type(host, 'do it');
    expect($$(host, 'chat-queued')).toHaveLength(1);
    await vi.waitFor(() => expect(($(host, 'chat-input') as HTMLTextAreaElement).value).toBe(''));
    const prompts = () => t.sent.filter((s) => s.method === 'chat:prompt').map((s) => s.payload);
    expect(prompts()).toHaveLength(1);

    delete refuse['chat:prompt'];
    ($(host, 'chat-send') as HTMLButtonElement).click();
    await vi.waitFor(() => tick());
    expect($$(host, 'chat-queued')).toHaveLength(0);
    expect(prompts()).toHaveLength(2);
    expect(prompts()[1]).toEqual(prompts()[0]);
  });

  it('starts with what was written while the chat was being started', async () => {
    const host = await render(fakeTransport(), { target: { chatId: 'chat-1', via: null, agent: 'codex', draft: 'and lint' } });
    expect(($(host, 'chat-input') as HTMLTextAreaElement | null)?.value ?? 'no box').toBe('and lint');
  });
});
