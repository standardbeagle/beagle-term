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

function render(queue: ChatQueueState, error: string | null = null, extra: Record<string, unknown> = {}): { ops: ChatQueueOp[]; el: HTMLElement } {
  const ops: ChatQueueOp[] = [];
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ChatQueue, { target: host, props: { queue, error, onOp: (op: ChatQueueOp) => ops.push(op), ...extra } });
  flushSync();
  return { ops, el: host };
}

function button(el: HTMLElement, label: string): HTMLButtonElement {
  const b = [...el.querySelectorAll('button')].find((x) => x.textContent?.trim() === label);
  if (!b) throw new Error(`no button "${label}" in ${el.innerHTML}`);
  return b as HTMLButtonElement;
}

const item = (id: string, text: string, state: 'queued' | 'uncertain' | 'dispatching' | 'moving' = 'queued') =>
  ({ id, text, state, createdAt: 0, interrupt: false, threadReady: false });

describe('ChatQueue', () => {
  it('renders nothing for an empty queue', () => {
    const { el } = render({ items: [], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.querySelector('[data-testid="chat-queue"]')).toBeNull();
  });

  it('shows each queued prompt as a chip with Edit, Remove and Send now, each an op for the daemon', () => {
    const { el, ops } = render({ items: [item('a', 'first'), item('b', 'second')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    const chips = el.querySelectorAll('[data-testid="chat-queue-item"]');
    expect(chips.length).toBe(2);
    expect(el.textContent).toContain('2 queued');
    expect(chips[0].querySelector('button[aria-label="Remove: first"]')).not.toBeNull();

    (chips[1].querySelector('button[aria-label="Send now: second"]') as HTMLButtonElement).click();
    (chips[0].querySelector('button[aria-label="Remove: first"]') as HTMLButtonElement).click();
    expect(ops).toEqual([{ op: 'sendNow', itemId: 'b' }, { op: 'remove', itemId: 'a' }]);
  });

  it('edits a chip in place and sends the edit as an op', async () => {
    const { el, ops } = render({ items: [item('a', 'first')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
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

  it('says how many prompts wait and why, with Continue', () => {
    const { el, ops } = render({ items: [item('a', 'first')], paused: 'You stopped the turn.', heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.querySelector('[data-testid="chat-queue-paused"]')?.textContent).toContain('You stopped the turn.');
    expect(el.querySelector('.queue-count')?.textContent).toBe('1 prompt waiting');
    button(el, 'Continue').click();
    expect(ops).toEqual([{ op: 'resume' }]);
  });

  it('says that prompts are not on disk, and stops saying it once they are', () => {
    const queue = { items: [item('a', 'first')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false };
    expect(render({ ...queue, notSaved: true }).el.querySelector('[data-testid="chat-queue-not-saved"]')?.textContent)
      .toContain("aren't saved to disk yet");
    if (mounted) unmount(mounted);
    host?.remove();
    expect(render(queue).el.querySelector('[data-testid="chat-queue-not-saved"]')).toBeNull();
  });

  it('says why nothing can be saved, and lets the user send anyway', () => {
    const { el, ops } = render({
      items: [item('a', 'first')], paused: 'The queue could not be saved, so nothing was sent.', heldForUpgrade: false, interrupting: null,
      threads: [], telling: false, notSaved: true, saveProblem: 'the disk is full', canSendUnsaved: true
    });
    expect(el.querySelector('[data-testid="chat-queue-not-saved"]')?.textContent).toContain('the disk is full');
    button(el, 'Send anyway').click();
    expect(ops).toEqual([{ op: 'sendUnsaved' }]);
  });

  it('offers Resend and Discard for an item whose delivery is uncertain, never Send now', () => {
    const { el, ops } = render({ items: [item('u', 'maybe', 'uncertain')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.textContent).toContain('Delivery uncertain');
    expect([...el.querySelectorAll('button')].some((b) => b.textContent?.trim() === 'Send now')).toBe(false);
    button(el, 'Resend').click();
    button(el, 'Discard').click();
    expect(ops).toEqual([{ op: 'resend', itemId: 'u' }, { op: 'discard', itemId: 'u' }]);
  });

  it('shows an item an interrupt is waiting to send as sending, and a refusal as an alert', () => {
    const { el } = render({ items: [item('a', 'urgent')], paused: null, heldForUpgrade: false, interrupting: 'a', threads: [], telling: false }, 'That prompt is no longer in the queue.');
    expect(el.textContent).toContain('Sending…');
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('no longer in the queue');
  });

  it('offers New thread only where the chat has threads, and Undo while the message moves', () => {
    const asked: string[] = [];
    const queue: ChatQueueState = {
      items: [item('a', 'first'), item('m', 'moving on', 'moving')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false
    };
    const { el, ops } = render(queue, null, { onNewThread: (id: string) => asked.push(id) });
    expect(el.querySelector('.queue-count')?.textContent).toBe('1 queued');
    button(el, 'New thread').click();
    expect(asked).toEqual(['a']);
    button(el, 'Undo').click();
    expect(ops).toEqual([{ op: 'threadUndo', itemId: 'm' }]);
  });

  it('says why a message still waits for its thread, and Undo sends it here', () => {
    const waiting = { ...item('m', 'moving on', 'moving'), waiting: '2 of 2 agents running' };
    const { el, ops } = render({ items: [waiting], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.textContent).toContain('when there is room: 2 of 2 agents running');
    expect(el.textContent).not.toContain('Starting its own thread');
    button(el, 'Undo').click();
    expect(ops).toEqual([{ op: 'threadUndo', itemId: 'm' }]);
  });

  it('has no New thread button for a provider without threads', () => {
    const { el } = render({ items: [item('a', 'first')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.textContent).not.toContain('New thread');
  });

  it('lists the threads the chat started, each with Open, Stop and send here, and Hide', () => {
    const thread = { id: 't', text: 'other work', chatId: 'p2', branch: 'thread/t', result: null, telling: false, told: false, uncommitted: 1 };
    const shown: unknown[] = [];
    const { el, ops } = render({ items: [], paused: null, heldForUpgrade: false, interrupting: null, threads: [thread], telling: false },
      null, { onShowThread: (t: unknown) => shown.push(t) });
    expect(el.querySelector('[data-testid="chat-thread"]')?.textContent).toContain('without your 1 uncommitted file');
    expect(el.querySelector('.queue-count')).toBeNull();
    button(el, 'Open').click();
    expect(shown).toEqual([thread]);
    button(el, 'Stop and send here').click();
    button(el, 'Hide').click();
    expect(ops).toEqual([{ op: 'threadBack', itemId: 't' }, { op: 'threadHide', itemId: 't' }]);
  });

  describe('a finished thread', () => {
    const thread = {
      id: 't', text: 'other work', chatId: 'p2', branch: 'thread/t', uncommitted: 0, telling: false, told: false,
      result: { outcome: 'done', message: 'Fixed it.', files: 2, names: ['a.cs', 'b.cs'], review: true }
    };
    const queue = (over: object = {}) =>
      ({ items: [], paused: null, heldForUpgrade: false, interrupting: null, threads: [{ ...thread, ...over }], telling: false });

    it('shows what it said and changed, and offers Review changes and Tell this chat', () => {
      const reviewed: unknown[] = [];
      const { el, ops } = render(queue(), null, { onReviewThread: (t: unknown) => reviewed.push(t) });
      const card = el.querySelector('[data-testid="chat-thread-result"]')!;
      expect(card.textContent).toContain('Fixed it.');
      expect(card.textContent).toContain('2 files changed on branch thread/t. Not merged.');
      button(el, 'Review changes').click();
      expect(reviewed).toEqual([thread]);
      button(el, 'Tell this chat').click();
      expect(ops).toEqual([{ op: 'threadTell', itemId: 't' }]);
    });

    it('says so once Claude will be told, and once it was', () => {
      expect(render(queue({ telling: true })).el.textContent).toContain('Claude will be told with your next message');
      unmount(mounted!);
      const { el } = render(queue({ told: true }));
      expect(el.textContent).toContain('Claude was told');
      expect(el.textContent).not.toContain('Tell this chat');
    });

    it('has nothing to review when nothing changed', () => {
      const { el } = render(queue({ result: { ...thread.result, files: 0, names: [], review: false } }), null, { onReviewThread: () => {} });
      expect(el.textContent).toContain('No files changed.');
      expect(el.textContent).not.toContain('Review changes');
    });
  });

  it('says which waiting message looks separate, and leaves the choice to the user', () => {
    const queue = { items: [{ ...item('a', 'write a changelog'), suggested: 'Release changelog' }, item('b', 'second')], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false };
    const started: string[] = [];
    const { el, ops } = render(queue, null, { onNewThread: (id: string) => started.push(id) });
    const chips = el.querySelectorAll('[data-testid="chat-queue-item"]');
    expect(chips[0].textContent).toContain('Looks separate: Release changelog');
    expect(chips[1].textContent).not.toContain('Looks separate');
    button(el, 'New thread').click();
    button(el, 'Keep here').click();
    expect(started).toEqual(['a']);
    expect(ops).toEqual([{ op: 'keepHere', itemId: 'a' }]);
  });

  it('says why a message moved by itself, with Undo', () => {
    const { el, ops } = render({ items: [{ ...item('a', 'write a changelog', 'moving'), auto: 'Release changelog' }], paused: null, heldForUpgrade: false, interrupting: null, threads: [], telling: false });
    expect(el.textContent).toContain('Looks separate: Release changelog. Starting its own thread');
    button(el, 'Undo').click();
    expect(ops).toEqual([{ op: 'threadUndo', itemId: 'a' }]);
  });
});
