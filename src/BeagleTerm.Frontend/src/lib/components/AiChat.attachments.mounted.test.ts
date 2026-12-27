// @vitest-environment happy-dom
import { afterEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL chat shell; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  getConnectionStatus: () => 'connected',
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

const host = vi.hoisted(() => ({ calls: [] as { method: string; payload: Record<string, unknown> }[], hold: null as Promise<void> | null }));
vi.mock('$lib/stores/rpc', () => ({
  tryRequest: async (method: string, payload: Record<string, unknown>) => {
    host.calls.push({ method, payload });
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1' } };
    if (method === 'files:uploadChunk') await host.hold;
    if (method === 'files:uploadEnd') return { ok: true, value: { path: '/remote/pasted-files/x/shot.png', insert: '', name: 'shot.png', bytes: 2 } };
    return { ok: true, value: {} };
  }
}));

import { mount, tick, unmount } from 'svelte';
import AiChat from './AiChat.svelte';
import { createAiChatSession, type AiChatSession } from '$lib/stores/ai-chat.svelte';

let root: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function close() {
  if (mounted) await unmount(mounted);
  mounted = null;
  root?.remove();
}

afterEach(async () => {
  await close();
  host.calls.length = 0;
  host.hold = null;
});

function show(session: AiChatSession, extra: Record<string, unknown> = {}) {
  root = document.createElement('div');
  document.body.appendChild(root);
  mounted = mount(AiChat as never, {
    target: root,
    props: {
      session,
      sessionManagerId: 'sm-remote',
      provider: { title: 'Test', icon: '*', assistantLabel: 'Agent', accentColor: 'accent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {},
      ...extra
    }
  }) as Record<string, unknown>;
  return root;
}

function live(): AiChatSession {
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  session.sessionId = 's-1';
  return session;
}

const shot = () => new File(['ab'], 'shot.png', { type: 'image/png' });

function fire(el: Element, type: string, fields: Record<string, unknown>): Event {
  const event = Object.assign(new Event(type, { bubbles: true, cancelable: true }), fields);
  el.dispatchEvent(event);
  return event;
}

const clipboard = (files: File[], text = '') => ({
  clipboardData: { items: files.map((f) => ({ kind: 'file', type: f.type, getAsFile: () => f })), getData: () => text }
});

const enter = (el: Element) => fire(el, 'keydown', { key: 'Enter' });
const chips = () => [...root!.querySelectorAll('[data-testid="chat-attachment"]')];

describe('files attached to a chat message', () => {
  it('a drop goes to the agent’s host, and the message waits for it', async () => {
    let arrive!: () => void;
    host.hold = new Promise((r) => { arrive = r; });
    const onSendMessage = vi.fn();
    const session = live();
    const el = show(session, { onSendMessage });
    await tick();
    const input = el.querySelector('textarea')!;
    const drop = fire(el.querySelector('.messages')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    expect(drop.defaultPrevented).toBe(true);
    session.inputValue = 'What is wrong here?';
    await tick();
    expect(chips()).toHaveLength(1);

    enter(input);
    await tick();
    expect(onSendMessage).not.toHaveBeenCalled();
    expect(session.inputValue).toBe('What is wrong here?');
    expect(el.querySelector('[data-testid="chat-attachment-note"]')?.textContent).toBe('Waiting for a file to arrive.');

    arrive();
    await vi.waitFor(() => expect(chips()[0].getAttribute('data-state')).toBe('complete'));
    enter(input);
    await tick();
    const content = 'What is wrong here?\n\nAttached files:\n- /remote/pasted-files/x/shot.png ("shot.png", 2 B)';
    expect(onSendMessage).toHaveBeenCalledWith(session, content);
    expect(session.messages.at(-1)?.content).toBe(content);
    expect(chips()).toHaveLength(0);
    for (const c of host.calls) expect(c.payload.sessionManagerId).toBe('sm-remote');
  });

  it('a pasted picture is attached and can be sent alone, also into the queue', async () => {
    const onQueueMessage = vi.fn();
    const session = live();
    const el = show(session, { onQueueMessage });
    session.isProcessing = true;
    await tick();
    const input = el.querySelector('textarea')!;
    expect(fire(input, 'paste', clipboard([shot()])).defaultPrevented).toBe(true);
    await vi.waitFor(() => expect(chips()[0]?.getAttribute('data-state')).toBe('complete'));
    enter(input);
    await tick();
    expect(onQueueMessage).toHaveBeenCalledWith(session, expect.stringMatching(/^Attached files:\n- \/remote/), false);
  });

  it('text beside a picture is pasted, and the picture is offered', async () => {
    const el = show(live());
    await tick();
    expect(fire(el.querySelector('textarea')!, 'paste', clipboard([shot()], 'words')).defaultPrevented).toBe(false);
    await tick();
    expect(chips()).toHaveLength(0);
    el.querySelector<HTMLButtonElement>('[data-testid="chat-attachment-offer"] .retry')!.click();
    await tick();
    expect(chips()).toHaveLength(1);
    expect(el.querySelector('[data-testid="chat-attachment-offer"]')).toBeNull();
  });

  it('the list outlives the component, and Compact leaves it alone', async () => {
    const onSendMessage = vi.fn();
    const session = live();
    const slashCommands = [{ name: 'compact' }];
    let el = show(session, { onSendMessage, slashCommands });
    await tick();
    fire(el.querySelector('.ai-chat')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    await vi.waitFor(() => expect(session.attachments.blocked).toBeNull());
    el.querySelector<HTMLButtonElement>('[data-testid="chat-compact"]')!.click();
    await tick();
    expect(onSendMessage).toHaveBeenCalledWith(session, '/compact');
    await close();
    el = show(session);
    await tick();
    expect(chips()).toHaveLength(1);
    expect(el.querySelector('.name')?.textContent).toBe('shot.png');
  });

  it('a chat that is not connected says so instead of taking the file', async () => {
    const session = live();
    session.isConnected = false;
    const el = show(session);
    await tick();
    fire(el.querySelector('.ai-chat')!, 'drop', { dataTransfer: { types: ['Files'], files: [shot()], items: [] } });
    await tick();
    expect(chips()).toHaveLength(0);
    expect(el.querySelector('[data-testid="chat-attachment-note"]')?.textContent).toMatch(/only while the chat is connected/);
  });
});
