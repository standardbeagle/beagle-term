// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import type { RpcOutcome } from '$lib/stores/rpc';
import type { MobileTransport } from '../transport';
import { createProjectAgents, START_AGENTS_OFF } from '../project-agents.svelte';
import StartAgent from './StartAgent.svelte';

function fakeTransport() {
  const subs = new Map<string, Set<(p: unknown) => void>>();
  const sent: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const transport: Pick<MobileTransport, 'request' | 'on' | 'onLink'> = {
    onLink: () => () => {},
    request: async <T,>(method: string, payload: Record<string, unknown> = {}): Promise<RpcOutcome<T>> => {
      sent.push({ method, payload });
      if (method === 'backlog:add')
        return { ok: true, value: { item: { id: 'bl_9', project: 'repo:/w/web', agent: payload.agent, prompt: payload.prompt ?? '', title: 'Agent session', state: 'queued', waitingText: '2 of 2 backlog agents running' } } as T };
      return { ok: true, value: { items: [] } as T };
    },
    on: <T,>(type: string, h: (p: T) => void) => {
      const set = subs.get(type) ?? new Set();
      set.add(h as (p: unknown) => void);
      subs.set(type, set);
      return () => set.delete(h as (p: unknown) => void);
    }
  };
  return { transport, sent, emit: (type: string, p: unknown) => subs.get(type)?.forEach((h) => h(p)) };
}

let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

async function render(canStart: boolean, onopen: (pid: string) => boolean = () => true) {
  const t = fakeTransport();
  const agents = createProjectAgents(t.transport, { key: 'repo:/w/web', name: 'web', hostKey: 'me@box:22', via: 'host:me@box:22' });
  agents.start();
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(StartAgent as never, { target: host, props: { agents, canStart, onopen } }) as Record<string, unknown>;
  await tick();
  return { t, host };
}

const q = (host: HTMLElement, id: string) => host.querySelector<HTMLElement>(`[data-testid="${id}"]`);

describe('Start agent on a project sheet', () => {
  it('without the Start agents scope, says how to turn it on and opens no form', async () => {
    const { t, host } = await render(false);
    q(host, 'mobile-project-start-agent')!.click();
    await tick();
    expect(q(host, 'mobile-start-agent-form')).toBeNull();
    expect(q(host, 'mobile-start-agent-message')?.textContent?.trim()).toBe(START_AGENTS_OFF);
    expect(t.sent.some((s) => s.method === 'backlog:add')).toBe(false);
  });

  it('queues the chosen agent with the task on the project’s host, says it is queued, then offers its terminal once it runs', async () => {
    const opened: string[] = [];
    const { t, host } = await render(true, (pid) => (opened.push(pid), true));
    q(host, 'mobile-project-start-agent')!.click();
    await tick();
    expect(q(host, 'mobile-start-agent-form')).not.toBeNull();

    const agy = q(host, 'mobile-start-agent-agy') as HTMLInputElement;
    agy.click();
    const prompt = q(host, 'mobile-start-agent-prompt') as HTMLTextAreaElement;
    prompt.value = 'tidy the README';
    prompt.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    q(host, 'mobile-start-agent-queue')!.click();

    await vi.waitFor(() => expect(q(host, 'mobile-start-agent-message')?.textContent).toMatch(/Queued — 2 of 2 backlog agents running/));
    const add = t.sent.find((s) => s.method === 'backlog:add')!;
    expect(add.payload).toEqual({ project: 'repo:/w/web', agent: 'agy', priority: 'normal', prompt: 'tidy the README', sessionManagerId: 'host:me@box:22' });
    expect(q(host, 'mobile-start-agent-form')).toBeNull();
    expect(q(host, 'mobile-backlog-item')?.textContent).toMatch(/queued/);
    expect(q(host, 'mobile-backlog-open')).toBeNull();

    t.emit('backlog:changed', {
      sessionId: 'host:me@box:22',
      item: { id: 'bl_9', project: 'repo:/w/web', agent: 'agy', title: 'tidy the README', state: 'running', processId: 'p-42', activity: 'working' }
    });
    await tick();
    expect(q(host, 'mobile-backlog-item')?.getAttribute('data-state')).toBe('running');
    q(host, 'mobile-backlog-open')!.click();
    expect(opened).toEqual(['p-42']);
  });

  it('"Start now if there’s room" asks for the front of the queue', async () => {
    const { t, host } = await render(true);
    q(host, 'mobile-project-start-agent')!.click();
    await tick();
    q(host, 'mobile-start-agent-now')!.click();
    await vi.waitFor(() => expect(t.sent.some((s) => s.method === 'backlog:add')).toBe(true));
    expect(t.sent.find((s) => s.method === 'backlog:add')!.payload).toEqual({
      project: 'repo:/w/web', agent: 'claude', priority: 'urgent', sessionManagerId: 'host:me@box:22'
    });
  });
});

describe('text written while the agent is being started', () => {
  it('goes to the chat that opens, without the part that was sent', async () => {
    const t = fakeTransport();
    const agents = createProjectAgents(t.transport, { key: 'repo:/w/web', name: 'web', hostKey: 'local', via: null });
    let begin!: () => void;
    let rest = '';
    const onstartchat = async (_agent: string, _prompt: string, written: () => string) => {
      await new Promise<void>((r) => (begin = r));
      rest = written();
      return null;
    };
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(StartAgent as never, { target: host, props: { agents, canStart: true, canChat: true, onopen: () => true, onstartchat } }) as Record<string, unknown>;
    await tick();
    q(host, 'mobile-project-start-agent')!.click();
    await tick();
    q(host, 'mobile-start-kind-chat')!.click();
    await tick();
    const box = q(host, 'mobile-start-agent-prompt') as HTMLTextAreaElement;
    const write = async (text: string) => { box.value = text; box.dispatchEvent(new Event('input', { bubbles: true })); await tick(); };
    await write('run the tests');
    q(host, 'mobile-start-chat')!.click();
    await tick();
    await write('run the tests and lint');
    begin();
    await vi.waitFor(() => expect(rest).toBe('and lint'));
  });
});
