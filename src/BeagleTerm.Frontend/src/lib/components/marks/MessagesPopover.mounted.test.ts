// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL popover; force Svelte's client builds (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});
const mockTryRequest = vi.hoisted(() => vi.fn());
vi.mock('$lib/stores/rpc', async (original) => ({ ...(await original<object>()), tryRequest: (...a: unknown[]) => mockTryRequest(...a) }));

import { mount, unmount, tick } from 'svelte';
import MessagesPopover from './MessagesPopover.svelte';
import { messagesPopover } from '$lib/stores/messages-popover.svelte';
import { processMessages } from '$lib/stores/process-messages.svelte';

const wire = (id: string, name: string) => ({ messageId: id, text: `<b>${id}</b>`, from: { name, paneId: '%1' }, sentAt: `2026-12-01T00:00:0${id.slice(1)}Z` });
const holds = (byId: Record<string, unknown[]>) =>
  mockTryRequest.mockImplementation(async (_m: string, p: { processId: string }) => ({ ok: true, value: { unread: byId[p.processId].length, messages: byId[p.processId] } }));
const all = (id: string) => [...document.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)];
async function settle() {
  for (let i = 0; i < 10; i++) {
    await tick();
    await Promise.resolve();
  }
}

describe('the messages popover', () => {
  let app: Record<string, unknown>;
  let mark: HTMLButtonElement;
  beforeEach(() => {
    mockTryRequest.mockReset();
    processMessages.reset();
    document.body.innerHTML = '<div id="app"></div><button id="mark">2</button>';
    mark = document.querySelector('#mark')!;
    mark.focus();
    app = mount(MessagesPopover, { target: document.querySelector('#app')! } as never) as Record<string, unknown>;
  });
  afterEach(() => {
    messagesPopover.close();
    unmount(app);
  });

  it('shows who sent each and its text as plain text, takes the focus, and gives it back on Escape', async () => {
    holds({ p1: [wire('m1', 'lead'), wire('m2', 'lead')] });
    messagesPopover.open([{ processId: 'p1', name: 'reviewer' }], 'reviewer', mark);
    await settle();
    expect(all('message-from').map((e) => e.textContent)).toEqual(['lead', 'lead']);
    expect(all('message')[0].textContent).toContain('<b>m1</b>');
    expect(document.activeElement?.closest('[data-testid="messages-popover"]')).not.toBeNull();
    // Only ever the read that cannot consume.
    expect(new Set(mockTryRequest.mock.calls.map((c) => c[0]))).toEqual(new Set(['process:messages']));
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    await settle();
    expect(all('messages-popover')).toHaveLength(0);
    expect(document.activeElement).toBe(mark);
  });

  it('keeps what the agent reads while it is open, marked read, and adds what arrives', async () => {
    processMessages.activity({ processId: 'p1', mail: { unread: 1 } });
    holds({ p1: [wire('m1', 'lead')] });
    messagesPopover.open([{ processId: 'p1', name: 'reviewer' }], 'reviewer', mark);
    await settle();
    holds({ p1: [wire('m2', 'lead'), wire('m3', 'lead')] });
    processMessages.activity({ processId: 'p1', mail: { unread: 2 } });
    await settle();
    expect(all('message').map((m) => [m.dataset.messageId, m.dataset.read ?? null])).toEqual([['m1', 'true'], ['m2', null], ['m3', null]]);
  });

  it('says which terminal each is for when it is about a whole desktop', async () => {
    holds({ p1: [wire('m1', 'lead')], p2: [wire('m2', 'lead')] });
    messagesPopover.open([{ processId: 'p1', name: 'reviewer' }, { processId: 'p2', name: 'builder' }], 'Desktop 1', mark);
    await settle();
    expect(all('message').map((m) => m.querySelector('.to')?.textContent)).toEqual(['to reviewer', 'to builder']);
  });

  it('a host that cannot show them says so', async () => {
    mockTryRequest.mockResolvedValue({ ok: false, error: new Error('This host runs an older BeagleTerm') });
    messagesPopover.open([{ processId: 'p1', name: 'reviewer' }], 'reviewer', mark);
    await settle();
    expect(document.querySelector('[role="alert"]')?.textContent).toContain('older BeagleTerm');
    expect(all('messages-none')).toHaveLength(0);
  });
});
