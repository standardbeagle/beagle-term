// @vitest-environment happy-dom
/**
 * A terminal the computer's window has open: wherever the phone types from, it says the same and offers the same
 * "Type anyway", which repeats exactly what was refused with the holder named.
 */
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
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
import { createMobileInbox, type MobileInboxStore } from '../mobile-inbox.svelte';
import InboxItem from './InboxItem.svelte';
import TerminalView from './TerminalView.svelte';
import FilesSheet from './FilesSheet.svelte';

const NOW = Date.parse('2026-12-24T12:00:00Z');
type Sent = { method: string; payload: Record<string, unknown> };
type Handler = (payload: Record<string, unknown>) => RpcOutcome<unknown>;

const ok = (value: unknown): RpcOutcome<unknown> => ({ ok: true, value });
const heldBy = (method: string, holderClientId: string): RpcOutcome<unknown> =>
  ({ ok: false, error: new RpcError('backend', method, 'c1', 'refused', { code: 'held', holderClientId }) });

function fakeTransport(handlers: Record<string, Handler>) {
  const sent: Sent[] = [];
  const transport: MobileTransport = {
    name: 'dev',
    start: async () => ({ kind: 'ready' }),
    saveFile: async () => ({ name: '', size: 0 }),
    scopes: async () => ['observe', 'respond'],
    request: async <T,>(method: string, payload: Record<string, unknown> = {}) => {
      sent.push({ method, payload });
      return (handlers[method]?.(payload) ?? ok({})) as RpcOutcome<T>;
    },
    on: () => () => {},
    onLink: () => () => {},
    linkStatus: () => 'connected'
  };
  return { transport, typed: () => sent.filter((s) => s.method === 'msg:send' || s.method.startsWith('screen:input')).map((s) => s.payload) };
}

let mounted: Record<string, unknown> | null = null;
let store: MobileInboxStore | null = null;
beforeEach(() => localStorage.clear());
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  store?.stop();
  store = null;
  document.body.innerHTML = '';
});

const typedForces = (t: { typed: () => Array<Record<string, unknown>> }) => t.typed().map((p) => p.force);
const accept = (host: HTMLElement) => host.querySelector<HTMLButtonElement>('[data-testid="terminal-type-anyway"]');

async function inboxRow(handlers: Record<string, Handler>) {
  const t = fakeTransport({
    'post:list': () => ok({ sessionManagerId: 'sm-1', posts: [] }),
    'process:listActivity': () => ok({ processes: [{ processId: 'p-ask', sessionManagerId: 'sm-1', state: 'needs-input', agent: 'claude' }] }),
    ...handlers
  });
  const s = (store = createMobileInbox(t.transport, { now: () => NOW, visible: () => false }));
  s.start();
  await vi.waitFor(() => expect(s.inbox.needs).toHaveLength(1));
  const host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(InboxItem as never, { target: host, props: { store: s, row: s.inbox.needs[0] } }) as Record<string, unknown>;
  await tick();
  return { host, ...t };
}

describe('a terminal the computer’s window has open, on the phone', () => {
  it('an inbox card’s quick reply refused as held can be accepted there, and repeats exactly what was refused', async () => {
    const { host, typed } = await inboxRow({
      'msg:send': (p) => (p.force === 'win-1' ? ok({ status: 'delivered' }) : heldBy('msg:send', 'win-1'))
    });
    const reply = host.querySelector<HTMLButtonElement>('[data-testid="mobile-quick-reply"]')!;
    const words = reply.textContent;
    reply.click();
    await vi.waitFor(() => expect(host.textContent).toContain('has this terminal open. Type here anyway?'));
    expect(accept(host), 'the question has no button to answer it').not.toBeNull();

    accept(host)!.click();
    await vi.waitFor(() => expect(typed()).toHaveLength(2));
    expect(typed()).toEqual([{ processId: 'p-ask', text: words }, { processId: 'p-ask', text: words, force: 'win-1' }]);
    await vi.waitFor(() => expect(host.textContent).not.toContain('Type here anyway?'));
  });

  it('the terminal’s compose box keeps the words until they are typed, then empties: they are not sent twice', async () => {
    let holder = 'win-1';
    const t = fakeTransport({
      'screen:watch': () => ok({ watchId: 'w-1' }),
      'msg:send': (p) => (p.force === holder ? ok({ status: 'delivered' }) : heldBy('msg:send', holder))
    });
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(TerminalView as never, {
      target: host,
      props: { transport: t.transport, target: { processId: 'p-ask', sessionManagerId: null, agent: 'claude' }, name: 'claude', scopes: ['respond'], onclose: () => {} }
    }) as Record<string, unknown>;
    await tick();
    const box = host.querySelector<HTMLTextAreaElement>('[data-testid="terminal-compose"]')!;
    box.value = 'run the tests';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    host.querySelector<HTMLButtonElement>('[data-testid="terminal-send"]')!.click();
    await vi.waitFor(() => expect(accept(host)?.disabled).toBe(false));
    expect(box.value).toBe('run the tests');

    // Another window took the terminal meanwhile: asked again, about that one, with the words still there.
    holder = 'win-2';
    accept(host)!.click();
    await vi.waitFor(() => expect(typedForces(t)).toEqual([undefined, 'win-1']));
    await vi.waitFor(() => expect(accept(host)?.disabled).toBe(false));
    expect(box.value).toBe('run the tests');

    accept(host)!.click();
    await vi.waitFor(() => expect(box.value).toBe(''));
    expect(typedForces(t)).toEqual([undefined, 'win-1', 'win-2']);
    expect(t.typed().every((p) => p.text === 'run the tests')).toBe(true);
  });

  async function terminalView(handlers: Record<string, Handler>, lines: string[], scopes = ['respond']) {
    let push: (p: unknown) => void = () => {};
    const t = fakeTransport({ 'screen:watch': () => ok({ watchId: 'w-1' }), ...handlers });
    t.transport.on = ((type: string, h: (p: unknown) => void) => {
      if (type === 'screen:event') push = h;
      return () => {};
    }) as MobileTransport['on'];
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(TerminalView as never, {
      target: host,
      props: { transport: t.transport, target: { processId: 'p-ask', sessionManagerId: null, agent: 'claude' }, name: 'claude', scopes, onclose: () => {} }
    }) as Record<string, unknown>;
    await tick();
    const event = (e: Record<string, unknown>) => push({ watchId: 'w-1', event: e });
    const show = (rows: string[]) =>
      event({ type: 'snapshot', seq: 1, cols: 60, rows: rows.length, lines: rows, cursor: { row: rows.length - 1, col: 0 }, state: 'needs-input' });
    await vi.waitFor(() => { show(lines); expect(host.textContent).toContain(lines[0]); });
    return { t, host, show, event };
  }

  it('an answer refused in the terminal view is not given to the next question with the same entries', async () => {
    const { t, host, show } = await terminalView({ 'screen:input': (p) => (p.force ? ok({}) : heldBy('screen:input', 'win-1')) },
      ['Run the tests?', '❯ 1. Yes', '  2. No']);
    const yes = () => host.querySelector<HTMLButtonElement>('[data-testid="terminal-answer"]')!;
    yes().click();
    await vi.waitFor(() => expect(accept(host)?.disabled).toBe(false));
    expect(host.querySelector('[data-testid="terminal-held-words"]')?.textContent).toBe('1. Yes');
    // The selection moved: still the same question.
    show(['Run the tests?', '  1. Yes', '❯ 2. No']);
    accept(host)!.click();
    await vi.waitFor(() => expect(typedForces(t)).toEqual([undefined, 'win-1']));

    await vi.waitFor(() => expect(yes().disabled).toBe(false));
    yes().click();
    await vi.waitFor(() => expect(accept(host)?.disabled).toBe(false));
    show(['Delete the build folder?', '❯ 1. Yes', '  2. No']);
    accept(host)!.click();
    await vi.waitFor(() => expect(host.textContent).toContain('Nothing was sent.'));
    expect(typedForces(t)).toEqual([undefined, 'win-1', undefined]);
  });

  it('Enter while the line is being typed does not send it twice, and a terminal that ends still shows it', async () => {
    let finish: (r: RpcOutcome<unknown>) => void = () => {};
    const { t, host, event } = await terminalView({ 'msg:send': () => new Promise((r) => (finish = r)) as never }, ['ready']);
    const box = host.querySelector<HTMLTextAreaElement>('[data-testid="terminal-compose"]')!;
    box.value = 'run the tests';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    const enter = () => box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    enter();
    await tick();
    enter();
    await tick();
    expect(t.typed()).toHaveLength(1);
    finish(heldBy('msg:send', 'win-1'));
    await vi.waitFor(() => expect(accept(host)?.disabled).toBe(false));
    event({ type: 'exit', seq: 2, exitCode: 0 });
    await vi.waitFor(() => expect(host.querySelector('[data-testid="terminal-unsent"]')?.textContent).toBe('run the tests'));
  });

  it('a file whose path is refused is accepted in the sheet that is open, which then closes the matter', async () => {
    const { t, host } = await terminalView({
      'screen:input': (p) => (p.force ? ok({}) : heldBy('screen:input', 'win-1')),
      'files:uploadBegin': () => ok({ uploadId: 'u1' }),
      'files:uploadEnd': () => ok({ path: '/w/a.txt', insert: '/w/a.txt' })
    }, ['ready'], ['respond', 'files']);
    host.querySelector<HTMLButtonElement>('[data-testid="terminal-files"]')!.click();
    await tick();
    const input = document.body.querySelector<HTMLInputElement>('[data-testid="mobile-files-input"]')!;
    Object.defineProperty(input, 'files', { value: [new File(['abc'], 'a.txt')], configurable: true });
    input.dispatchEvent(new Event('change', { bubbles: true }));
    const sheet = () => document.body.querySelector<HTMLElement>('[data-testid="mobile-files-held"]');
    await vi.waitFor(() => expect(sheet()?.textContent).toContain('/w/a.txt'));
    accept(sheet()!)!.click();
    await vi.waitFor(() => expect(document.body.querySelector('[data-testid="mobile-files-status"]')?.textContent).toContain('Attached.'));
    const [first, again] = t.typed();
    expect(again).toMatchObject({ processId: first.processId, data: first.data, force: 'win-1' });
    expect(sheet()).toBeNull();
  });

  it('the Files sheet, which covers the terminal’s line, offers the same', async () => {
    const onaccept = vi.fn();
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(FilesSheet as never, {
      target: host,
      props: { files: { allowed: true, status: null }, canType: true, refused: { text: 'Type here anyway?', words: '/w/a.txt', accept: onaccept }, onclose: () => {} }
    }) as Record<string, unknown>;
    await tick();
    const button = document.body.querySelector<HTMLButtonElement>('[data-testid="terminal-type-anyway"]')!;
    expect(document.body.textContent).toContain('/w/a.txt');
    button.click();
    expect(onaccept).toHaveBeenCalledOnce();
  });
});
