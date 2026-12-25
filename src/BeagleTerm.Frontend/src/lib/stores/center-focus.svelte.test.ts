// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Client reactivity: the server build's $effect never runs, and serveCenterFocus is an effect.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync } from 'svelte';
import {
  createCenterFocus,
  serveCenterFocus,
  CENTER_FOCUS_WAIT_MS,
  type CenterFocus
} from './center-focus.svelte';
import {
  findCenterTarget,
  focusMovedSince,
  modalOpen,
  type CenterFocusSpec
} from '$lib/utils/center-focus';
import { HANG_MS } from '../../test-setup/test-timeouts';

// --- A desktop's center, shaped as Terminal.svelte renders it --------------------------------

function el<K extends keyof HTMLElementTagNameMap>(tag: K, attrs: Record<string, string> = {}, parent?: Element) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  parent?.appendChild(e);
  return e;
}

function center(desktopId: string): HTMLElement {
  const root = el('div', { class: 'terminal', 'data-center-root': desktopId }, document.body);
  el('div', { class: 'output-container' }, root);
  const slot = el('div', { class: 'command-input-slot' }, root);
  el('textarea', { class: 'command-input' }, slot);
  return root;
}

function addXterm(root: HTMLElement, executionId: string, parked = false): HTMLTextAreaElement {
  const out = root.querySelector('.output-container')!;
  const slot = el('div', { class: parked ? 'exec-slot parked' : 'exec-slot' }, out);
  const block = el('div', { 'data-execution-id': executionId }, slot);
  const xterm = el('div', { class: 'xterm' }, block);
  return el('textarea', { class: 'xterm-helper-textarea' }, xterm);
}

function addChat(root: HTMLElement, processId: string, disabled = false) {
  const out = root.querySelector('.output-container')!;
  const host = el('div', { class: 'agent-host', 'data-process-id': processId }, out);
  const chat = el('div', { class: 'ai-chat', tabindex: '-1' }, host);
  const area = el('div', { class: 'input-area' }, chat);
  const input = el('textarea', disabled ? { disabled: '' } : {}, area);
  return { chat, input };
}

function hideInput(root: HTMLElement) {
  root.querySelector('.command-input-slot')!.classList.add('input-hidden');
}

async function until(cond: () => boolean, ms = HANG_MS): Promise<void> {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error('timed out waiting');
    await new Promise((r) => setTimeout(r, 10));
  }
}

const disposers: (() => void)[] = [];

function serve(store: CenterFocus, desktopId: string, spec: () => CenterFocusSpec, active: () => boolean = () => true) {
  const root = () => document.querySelector(`[data-center-root="${desktopId}"]`);
  disposers.push($effect.root(() => {
    serveCenterFocus({ desktopId: () => desktopId, isActive: active, root, spec }, store);
  }));
}

beforeEach(() => { document.body.innerHTML = ''; });
afterEach(() => { while (disposers.length) disposers.pop()!(); });

describe('findCenterTarget: the input each kind of front types into', () => {
  it('a console: its command input, never a hidden one', () => {
    const root = center('d1');
    expect(findCenterTarget(root, { kind: 'input' })).toBe(root.querySelector('.command-input'));
    hideInput(root);
    expect(findCenterTarget(root, { kind: 'input' })).toBeNull();
  });

  it('a terminal: the named execution\'s xterm, never a parked one', () => {
    const root = center('d1');
    const parked = addXterm(root, 'e-other', true);
    const mine = addXterm(root, 'e-mine');
    expect(findCenterTarget(root, { kind: 'xterm', executionId: 'e-mine' })).toBe(mine);
    expect(findCenterTarget(root, { kind: 'xterm', executionId: 'e-other' })).toBeNull();
    expect(findCenterTarget(root, { kind: 'xterm', executionId: null })).toBe(mine);
    expect(findCenterTarget(root, { kind: 'xterm', executionId: 'not-mounted' })).toBeNull();
    expect(parked).toBeTruthy();
  });

  it('a chat: its composer, or the chat itself while the composer is disabled mid-turn', () => {
    const root = center('d1');
    const a = addChat(root, 'agent-a');
    const b = addChat(root, 'agent-b', true);
    expect(findCenterTarget(root, { kind: 'chat', processId: 'agent-a' })).toBe(a.input);
    expect(findCenterTarget(root, { kind: 'chat', processId: 'agent-b' })).toBe(b.chat);
    expect(findCenterTarget(root, { kind: 'chat', processId: 'agent-c' })).toBeNull();
  });

  it('nothing in front: nothing', () => {
    expect(findCenterTarget(center('d1'), { kind: 'none' })).toBeNull();
  });
});

describe('the guards', () => {
  it('modalOpen sees a dialog on screen, not one inside a hidden desktop', () => {
    const hidden = el('div', { class: 'desktop-content hidden' }, document.body);
    el('div', { role: 'dialog', 'aria-modal': 'true' }, hidden);
    expect(modalOpen()).toBe(false);
    el('div', { role: 'dialog', 'aria-modal': 'true' }, document.body);
    expect(modalOpen()).toBe(true);
  });

  it('focusMovedSince: unchanged, body, the center itself or a removed origin is not a move', () => {
    const root = center('d1');
    const origin = el('button', {}, document.body);
    const field = el('input', {}, document.body);
    const inCenter = root.querySelector('.command-input')!;
    expect(focusMovedSince(origin, origin, root)).toBe(false);
    expect(focusMovedSince(origin, document.body, root)).toBe(false);
    expect(focusMovedSince(origin, inCenter, root)).toBe(false);
    expect(focusMovedSince(origin, field, root)).toBe(true);
    origin.remove();
    expect(focusMovedSince(origin, field, root)).toBe(false);
  });
});

describe('centerFocus requests', () => {
  it('lands on the chat composer of the front', async () => {
    const store = createCenterFocus();
    const root = center('d1');
    hideInput(root);
    const { input } = addChat(root, 'agent');
    serve(store, 'd1', () => ({ kind: 'chat', processId: 'agent' }));
    store.request('d1');
    flushSync();
    await until(() => document.activeElement === input);
    expect(store.current).toBeNull();
  });

  it('focuses without scrolling: a focus() that scrolls pans every ancestor, the window included', () => {
    const store = createCenterFocus({ now: () => 0, doc: () => document });
    const root = center('d1');
    const input = root.querySelector<HTMLTextAreaElement>('.command-input')!;
    const focus = vi.spyOn(input, 'focus');
    store.request('d1');
    const req = store.current!; // the store's own (proxied) request, as its server reads it
    expect(store.attempt(req, root, { kind: 'input' })).toBe('done');
    expect(focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(document.activeElement).toBe(input);
  });

  it('waits for a target that is not mounted yet (a terminal block arriving after re-attach)', async () => {
    // A stopped clock: the store gives up after CENTER_FOCUS_WAIT_MS on its own clock, and a runner
    // that stalls past it while this test sleeps would read as "stopped waiting" rather than "slow".
    const store = createCenterFocus({ now: () => 0, doc: () => document });
    const root = center('d1');
    hideInput(root);
    serve(store, 'd1', () => ({ kind: 'xterm', executionId: 'e1' }));
    store.request('d1');
    flushSync();
    await new Promise((r) => setTimeout(r, 200));
    expect(store.current).not.toBeNull();
    const xterm = addXterm(root, 'e1');
    await until(() => document.activeElement === xterm);
  });

  it('does not take focus out from under an open dialog, and goes in when it closes', async () => {
    const store = createCenterFocus();
    const root = center('d1');
    const dialog = el('div', { role: 'dialog', 'aria-modal': 'true' }, document.body);
    const field = el('input', {}, dialog);
    field.focus();
    serve(store, 'd1', () => ({ kind: 'input' }));
    store.request('d1');
    flushSync();
    await new Promise((r) => setTimeout(r, 200));
    expect(document.activeElement).toBe(field);
    dialog.remove();
    await until(() => document.activeElement === root.querySelector('.command-input'));
  });

  it('never steals from a field the user moved to after asking', async () => {
    const store = createCenterFocus();
    const root = center('d1');
    hideInput(root);
    serve(store, 'd1', () => ({ kind: 'xterm', executionId: 'e1' }));
    store.request('d1');
    flushSync();
    const field = el('input', {}, document.body);
    field.focus();
    addXterm(root, 'e1');
    await until(() => store.current === null);
    expect(document.activeElement).toBe(field);
  });

  it('waits as long as the session takes to connect, and gives the input what was typed meanwhile', () => {
    let now = 1000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    const uninstall = store.install();
    const root = center('d1');
    const input = root.querySelector<HTMLTextAreaElement>('.command-input')!;
    input.disabled = true;
    store.request('d1');
    const req = store.current!;
    for (let waited = 0; waited < 6 * CENTER_FOCUS_WAIT_MS; waited += CENTER_FOCUS_WAIT_MS - 1) {
      expect(store.attempt(req, root, { kind: 'input', connecting: true })).toBe('wait');
      now += CENTER_FOCUS_WAIT_MS - 1;
    }
    for (const key of 'ls') document.body.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    input.disabled = false;
    expect(store.attempt(req, root, { kind: 'input', connecting: false })).toBe('done');
    expect(input.value).toBe('ls');
    uninstall();
  });

  it('waits for a terminal whose session is still connecting, then gives it the keyboard', () => {
    let now = 1000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    const root = center('d1');
    store.request('d1');
    const req = store.current!;
    for (let waited = 0; waited < 6 * CENTER_FOCUS_WAIT_MS; waited += CENTER_FOCUS_WAIT_MS - 1) {
      expect(store.attempt(req, root, { kind: 'xterm', executionId: null, connecting: true })).toBe('wait');
      now += CENTER_FOCUS_WAIT_MS - 1;
    }
    const xterm = addXterm(root, 'e1');
    expect(store.attempt(req, root, { kind: 'xterm', executionId: 'e1' })).toBe('done');
    expect(document.activeElement).toBe(xterm);
  });

  it('stops waiting once a connect has failed', () => {
    let now = 1000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    const root = center('d1');
    root.querySelector<HTMLTextAreaElement>('.command-input')!.disabled = true;
    store.request('d1');
    const req = store.current!;
    expect(store.attempt(req, root, { kind: 'input', connecting: true })).toBe('wait');
    now += CENTER_FOCUS_WAIT_MS + 1;
    expect(store.attempt(req, root, { kind: 'input', connecting: false })).toBe('dropped');
  });

  it('ages out: a request older than the wait is dropped, not fulfilled later out of nowhere', () => {
    let now = 1000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    const root = center('d1');
    const req = store.request('d1')!;
    now += CENTER_FOCUS_WAIT_MS + 1;
    expect(store.attempt(req, root, { kind: 'input' })).toBe('dropped');
    expect(document.activeElement).not.toBe(root.querySelector('.command-input'));
  });

  it('only the named desktop serves it, and only while it is on screen', async () => {
    const store = createCenterFocus();
    const r1 = center('d1');
    const r2 = center('d2');
    let active = $state('d1');
    serve(store, 'd1', () => ({ kind: 'input' }), () => active === 'd1');
    serve(store, 'd2', () => ({ kind: 'input' }), () => active === 'd2');
    store.request('d2');
    flushSync();
    await new Promise((r) => setTimeout(r, 150));
    expect(document.activeElement).not.toBe(r1.querySelector('.command-input'));
    expect(document.activeElement).not.toBe(r2.querySelector('.command-input'));
    active = 'd2';
    flushSync();
    await until(() => document.activeElement === r2.querySelector('.command-input'));
  });
});

describe('noteActiveDesktop / noteWindowFocus', () => {
  it('a switch asks for the new center when focus was in a center or nowhere', () => {
    const store = createCenterFocus();
    const r1 = center('d1');
    store.noteActiveDesktop('d1');
    expect(store.current).toBeNull(); // the first report is the page opening, not a switch
    (r1.querySelector('.command-input') as HTMLElement).focus();
    store.noteActiveDesktop('d2');
    expect(store.current?.desktopId).toBe('d2');
    store.reset();
    store.noteActiveDesktop('d1');
    (document.activeElement as HTMLElement | null)?.blur();
    store.noteActiveDesktop('d3');
    expect(store.current?.desktopId).toBe('d3');
  });

  it('a switch made from the rail leaves focus in the rail', () => {
    const store = createCenterFocus();
    const row = el('button', { class: 'rail-row' }, document.body);
    store.noteActiveDesktop('d1');
    row.focus();
    store.noteActiveDesktop('d2');
    expect(store.current).toBeNull();
  });

  it('window focus asks only when nothing has focus', () => {
    const store = createCenterFocus();
    store.noteWindowFocus('d1');
    expect(store.current?.desktopId).toBe('d1');
    store.reset();
    el('input', {}, document.body).focus();
    store.noteWindowFocus('d1');
    expect(store.current).toBeNull();
  });
});
