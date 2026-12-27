// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

/** A file pasted into or dropped on a question's card, or chosen with its button, goes with the answer: a card, a form, an interview round. */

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
vi.mock('$lib/stores/messages', () => ({
  send: () => {}, on: () => () => {}, onConnectionChange: () => () => {}, discardQueued: () => {}, getConnectionStatus: () => 'connected'
}));

const host = vi.hoisted(() => ({ calls: [] as { method: string; payload: Record<string, unknown> }[], hold: null as Promise<void> | null }));
vi.mock('$lib/stores/rpc', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/rpc')>()),
  tryRequest: async (method: string, payload: Record<string, unknown>) => {
    host.calls.push({ method, payload });
    if (method === 'files:uploadBegin') return { ok: true, value: { uploadId: 'u1', forAnswer: true } };
    if (method === 'files:uploadChunk') await host.hold;
    if (method === 'files:uploadEnd') return { ok: true, value: { path: '/h/x/shot.png', insert: '', name: 'shot.png', bytes: 2 } };
    return { ok: true, value: {} };
  }
}));

import { flushSync, mount, unmount } from 'svelte';
import PostCard from './PostCard.svelte';
import SurfaceCard from '$lib/components/surfaces/SurfaceCard.svelte';
import { parseSurface } from '$lib/stores/surfaces.svelte';
import { parsePost, posts } from '$lib/stores/posts.svelte';

Element.prototype.scrollIntoView ??= function scrollIntoView() {};

let root: HTMLElement;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  posts.reset();
  host.calls.length = 0;
  host.hold = null;
  root = document.body.appendChild(document.createElement('div'));
});
afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  root.remove();
});

function show(component: unknown, props: Record<string, unknown>) {
  mounted = mount(component as never, { target: root, props } as never) as Record<string, unknown>;
  flushSync();
}

const shot = () => new File(['ab'], 'shot.png', { type: 'image/png' });
const chip = () => root.querySelector('[data-testid="chat-attachment"]');
const press = (label: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent?.trim() === label)!;
const answers = (method: string) => host.calls.filter((c) => c.method === method).map((c) => c.payload);

function drop(on: string, files = [shot()]) {
  const event = Object.assign(new Event('drop', { bubbles: true, cancelable: true }), { dataTransfer: { types: ['Files'], files, items: [] } });
  root.querySelector(on)!.dispatchEvent(event);
  flushSync();
  return event;
}
function paste(on: string) {
  const f = shot();
  const event = Object.assign(new Event('paste', { bubbles: true, cancelable: true }),
    { clipboardData: { items: [{ kind: 'file', type: f.type, getAsFile: () => f }], getData: () => '' } });
  root.querySelector(on)!.dispatchEvent(event);
  flushSync();
  return event;
}
const arrived = () => vi.waitFor(() => { flushSync(); expect(chip()?.getAttribute('data-state')).toBe('complete'); });

const card = (over: Record<string, unknown> = {}) => parsePost({
  id: 'n1', projectKey: 'p', projectName: 'app', kind: 'action', title: 'Which one is broken?', state: 'open', answerable: true, replyable: false,
  question: { prompt: 'Which one is broken?', multiple: false, freeText: true, options: [], recommended: [] }, actions: [],
  from: { processId: 'p-agent', name: 'claude' }, createdAt: '2026-12-01T09:00:00Z', updatedAt: '2026-12-01T09:00:00Z', postedAt: '2026-12-01T09:00:00Z', ...over
}, 'local', 'sm1')!;
const surface = (over: Record<string, unknown>) => parseSurface({
  id: 's1', ownerProcessId: 'p-agent', title: 'Asked', placement: 'panel', state: 'fresh', seq: 1, updatedAt: 'v1', actions: [],
  review: { state: 'pending', since: '2026-12-01T09:00:00Z' }, ...over
}, 'sm1')!;

describe('files on a question', () => {
  it('a picture pasted into a card is an answer by itself, once it has arrived', async () => {
    let arrive!: () => void;
    host.hold = new Promise((r) => { arrive = r; });
    show(PostCard, { post: card() });
    const send = () => root.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!;
    expect(send().disabled).toBe(true);
    expect(paste('[data-testid="post-reply"]').defaultPrevented).toBe(true);
    await vi.waitFor(() => { flushSync(); expect(chip()).not.toBeNull(); });
    expect(send().disabled).toBe(true);
    arrive();
    await arrived();
    expect(send().disabled).toBe(false);
    send().click();
    await vi.waitFor(() => { flushSync(); expect(chip()).toBeNull(); });
    expect(answers('files:uploadBegin')).toMatchObject([{ sessionManagerId: 'sm1', for: 'post:n1', type: 'image/png' }]);
    expect(answers('post:answer').concat(answers('notice:answer'))).toMatchObject([{ id: 'n1', files: [{ uploadId: 'u1' }] }]);
    expect(answers('files:uploadAbort')).toEqual([]);
  });

  it('is still there when the card was closed and opened again', async () => {
    show(PostCard, { post: card() });
    drop('.post-card');
    await arrived();
    await unmount(mounted!);
    show(PostCard, { post: card() });
    expect(chip()?.getAttribute('data-state')).toBe('complete');
  });

  it('a question that asks for a file says which kinds, and another kind is not sent', async () => {
    show(PostCard, { post: card({ question: { multiple: false, freeText: false, options: [], recommended: [], files: ['.pdf'] } }) });
    expect(root.querySelector('[data-testid="question-files-asked"]')!.textContent).toBe('Asks for a file: .pdf');
    expect(root.querySelector<HTMLInputElement>('[data-testid="question-attach-input"]')!.accept).toBe('.pdf');
    drop('.post-card');
    expect(chip()).toBeNull();
    expect(root.textContent).toContain('This question takes .pdf. Not attached: shot.png.');
    expect(answers('files:uploadBegin')).toEqual([]);
  });

  it('a file left out is still named once the others have arrived', async () => {
    show(PostCard, { post: card({ question: { multiple: false, freeText: false, options: [], recommended: [], files: ['image/*'] } }) });
    drop('.post-card', [shot(), new File(['x'], 'notes.txt', { type: 'text/plain' })]);
    await arrived();
    expect(root.querySelector('[data-testid="chat-attachment-note"]')?.textContent).toBe('This question takes pictures. Not attached: notes.txt.');
  });

  it('a file of the kind asked for is the whole answer', async () => {
    show(PostCard, { post: card({ question: { multiple: false, freeText: false, options: [], recommended: [], files: ['image/*'] } }) });
    drop('.post-card');
    await arrived();
    root.querySelector<HTMLButtonElement>('[data-testid="post-send"]')!.click();
    await vi.waitFor(() => { flushSync(); expect(chip()).toBeNull(); });
    expect(answers('post:answer').concat(answers('notice:answer'))).toMatchObject([{ id: 'n1', files: [{ uploadId: 'u1' }] }]);
  });

  it('a file dropped on a form goes with the button that is pressed', async () => {
    show(SurfaceCard, { surface: surface({ kind: 'form', data: { fields: [{ name: 'why' }] }, actions: [{ id: 'go', label: 'Go', effect: { type: 'event' } }] }) });
    expect(drop('.surface').defaultPrevented).toBe(true);
    await arrived();
    press('Go').click();
    await vi.waitFor(() => { flushSync(); expect(chip()).toBeNull(); });
    expect(answers('files:uploadBegin')).toMatchObject([{ for: 'surface:p-agent/s1#' }]);
    expect(answers('surface:action')).toMatchObject([{ actionId: 'go', files: [{ uploadId: 'u1' }] }]);
  });

  it('a file dropped on an interview round goes with that round, alone if nothing else is answered', async () => {
    show(SurfaceCard, { surface: surface({ kind: 'frame', data: { app: 'beagle-interview/1', status: 'asking', round: 2, title: 'Round',
      questions: [{ id: 'q', kind: 'choice', title: 'Pick', options: [{ id: 'a', label: 'A' }, { id: 'b', label: 'B' }] }], html: '<p></p>' } }) });
    await vi.waitFor(() => { flushSync(); expect(root.querySelector('[data-testid="interview"] [data-testid="question-attach"]')).not.toBeNull(); }, { timeout: 20_000 });
    drop('[data-testid="interview"]');
    await arrived();
    // One list, not one for the card and one for the interview in it.
    expect(root.querySelectorAll('[data-testid="chat-attachment"]')).toHaveLength(1);
    press('Send only my files').click();
    await vi.waitFor(() => expect(answers('surface:action')).toHaveLength(1));
    expect(answers('files:uploadBegin')).toMatchObject([{ for: 'surface:p-agent/s1#2' }]);
    expect(answers('surface:action')).toMatchObject([{ actionId: 'answer', values: { round: 2 }, files: [{ uploadId: 'u1' }] }]);
  }, 30_000);

  it('the session server’s own questions, notes and pages that ask nothing take none', () => {
    const go = [{ id: 'allow', label: 'Allow', effect: { type: 'event' } }];
    for (const s of [surface({ kind: 'form', carrier: 'daemon', data: {}, actions: go }), surface({ kind: 'markdown', data: { markdown: 'x' }, review: undefined, actions: go }),
      surface({ kind: 'form', data: {}, state: 'closed', actions: go })]) {
      show(SurfaceCard, { surface: s });
      expect(root.querySelector('[data-testid="question-attach"]')).toBeNull();
      expect(drop('.surface').defaultPrevented).toBe(false);
      void unmount(mounted!);
      mounted = null;
    }
  });
});
