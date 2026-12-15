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
vi.mock('$lib/stores/rpc', () => ({ tryRequest: () => Promise.resolve({ ok: true, value: {} }) }));

import { mount, unmount, tick, flushSync } from 'svelte';
import ChatQueue from './ChatQueue.svelte';
import type { ChatQueueOp, ChatQueueState } from '$lib/stores/chat-queue';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

function render(queue: ChatQueueState, error: string | null = null): { ops: ChatQueueOp[]; el: HTMLElement } {
  const ops: ChatQueueOp[] = [];
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ChatQueue, { target: host, props: { queue, error, onOp: (op: ChatQueueOp) => ops.push(op) } });
  flushSync();
  return { ops, el: host };
}

function button(el: HTMLElement, label: string): HTMLButtonElement {
  const b = [...el.querySelectorAll('button')].find((x) => x.textContent?.trim() === label);
  if (!b) throw new Error(`no button "${label}" in ${el.innerHTML}`);
  return b as HTMLButtonElement;
}

const item = (id: string, text: string, state: 'queued' | 'uncertain' | 'dispatching' = 'queued') =>
  ({ id, text, state, createdAt: 0, interrupt: false });

describe('ChatQueue', () => {
  it('renders nothing for an empty queue', () => {
    const { el } = render({ items: [], paused: null, heldForUpgrade: false, interrupting: null });
    expect(el.querySelector('[data-testid="chat-queue"]')).toBeNull();
  });

  it('shows each queued prompt as a chip with Edit, Remove and Send now, each an op for the daemon', () => {
    const { el, ops } = render({ items: [item('a', 'first'), item('b', 'second')], paused: null, heldForUpgrade: false, interrupting: null });
    const chips = el.querySelectorAll('[data-testid="chat-queue-item"]');
    expect(chips.length).toBe(2);
    expect(el.textContent).toContain('2 queued');
    expect(chips[0].querySelector('button[aria-label="Remove: first"]')).not.toBeNull();

    (chips[1].querySelector('button[aria-label="Send now: second"]') as HTMLButtonElement).click();
    (chips[0].querySelector('button[aria-label="Remove: first"]') as HTMLButtonElement).click();
    expect(ops).toEqual([{ op: 'sendNow', itemId: 'b' }, { op: 'remove', itemId: 'a' }]);
  });

  it('edits a chip in place and sends the edit as an op', async () => {
    const { el, ops } = render({ items: [item('a', 'first')], paused: null, heldForUpgrade: false, interrupting: null });
    button(el, 'Edit').click();
    flushSync();
    const box = el.querySelector('textarea[aria-label="Edit queued prompt"]') as HTMLTextAreaElement;
    expect(box.value).toBe('first');
    box.value = 'first, revised';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    button(el, 'Save').click();
    await tick();
    expect(ops).toEqual([{ op: 'edit', itemId: 'a', text: 'first, revised' }]);
  });

  it('says why a paused queue is paused, with Resume', () => {
    const { el, ops } = render({ items: [item('a', 'first')], paused: 'You stopped the turn.', heldForUpgrade: false, interrupting: null });
    expect(el.querySelector('[data-testid="chat-queue-paused"]')?.textContent).toContain('You stopped the turn.');
    button(el, 'Resume').click();
    expect(ops).toEqual([{ op: 'resume' }]);
  });

  it('offers Resend and Discard for an item whose delivery is uncertain, never Send now', () => {
    const { el, ops } = render({ items: [item('u', 'maybe', 'uncertain')], paused: null, heldForUpgrade: false, interrupting: null });
    expect(el.textContent).toContain('Delivery uncertain');
    expect([...el.querySelectorAll('button')].some((b) => b.textContent?.trim() === 'Send now')).toBe(false);
    button(el, 'Resend').click();
    button(el, 'Discard').click();
    expect(ops).toEqual([{ op: 'resend', itemId: 'u' }, { op: 'discard', itemId: 'u' }]);
  });

  it('shows an item an interrupt is waiting to send as sending, and a refusal as an alert', () => {
    const { el } = render({ items: [item('a', 'urgent')], paused: null, heldForUpgrade: false, interrupting: 'a' }, 'That prompt is no longer in the queue.');
    expect(el.textContent).toContain('Sending…');
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('no longer in the queue');
  });
});
