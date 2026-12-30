// @vitest-environment happy-dom
/**
 * The focus contract (docs/features/focus.md), rule by rule, against the one owner.
 * center-focus.svelte.test.ts covers the request/serve cycle itself; this file covers what the
 * contract adds to it: per-desktop memory, user vs automatic focus, spawned terminals, dialogs
 * that appear on their own, layers the user opens, a capture's quiet switch, and typed-ahead keys.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

// Client reactivity: the server build's $effect never runs, and serveCenterFocus is an effect.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync } from 'svelte';
import { CENTER_FOCUS_WAIT_MS, createCenterFocus, serveCenterFocus, type CenterFocus, type SpawnClaim } from './center-focus.svelte';
import { focusIsLost, isTypingTarget, type CenterFocusSpec } from '$lib/utils/center-focus';
import { HANG_MS } from '../../test-setup/test-timeouts';

function el<K extends keyof HTMLElementTagNameMap>(tag: K, attrs: Record<string, string> = {}, parent?: Element) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  parent?.appendChild(e);
  return e;
}

/** A desktop as App.svelte renders it: `.desktop-content[data-desktop-id]` around its center. */
function desktop(id: string, hidden = false) {
  const content = el('div', { class: hidden ? 'desktop-content hidden' : 'desktop-content', 'data-desktop-id': id }, document.body);
  const root = el('div', { class: 'terminal', 'data-center-root': id }, content);
  const out = el('div', { class: 'output-container' }, root);
  const slot = el('div', { class: 'command-input-slot' }, root);
  const input = el('textarea', { class: 'command-input' }, slot);
  return { content, root, out, input };
}

function block(out: Element, executionId: string) {
  const slot = el('div', { class: 'exec-slot' }, out);
  const b = el('div', { 'data-execution-id': executionId }, slot);
  const header = el('div', { 'data-block-header': '', tabindex: '0' }, b);
  const container = el('div', { class: 'pty-container' }, b);
  const xterm = el('div', { class: 'xterm' }, container);
  const helper = el('textarea', { class: 'xterm-helper-textarea' }, xterm);
  return { block: b, header, container, helper };
}

function hide(content: HTMLElement, hidden: boolean) {
  content.classList.toggle('hidden', hidden);
}

function key(k: string, init: KeyboardEventInit = {}) {
  const e = new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...init });
  (document.activeElement ?? document.body).dispatchEvent(e);
  return e;
}

const disposers: (() => void)[] = [];
afterEach(() => {
  while (disposers.length) disposers.pop()!();
  (document.activeElement as HTMLElement | null)?.blur?.();
  document.body.innerHTML = '';
});

function install(store: CenterFocus) {
  disposers.push(store.install(window));
}

function serve(store: CenterFocus, id: string, spec: () => CenterFocusSpec, active: () => boolean) {
  const root = () => document.querySelector(`[data-center-root="${id}"]`);
  disposers.push($effect.root(() => {
    serveCenterFocus({ desktopId: () => id, isActive: active, root, spec }, store);
  }));
}

async function until(cond: () => boolean, ms = HANG_MS): Promise<void> {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error('timed out waiting');
    await new Promise((r) => setTimeout(r, 10));
  }
}

describe('typing targets and lost focus', () => {
  it('a field, an editor and a terminal are typed into; a button or checkbox is not', () => {
    expect(isTypingTarget(el('input', { type: 'text' }, document.body))).toBe(true);
    expect(isTypingTarget(el('textarea', {}, document.body))).toBe(true);
    const xterm = el('div', { class: 'xterm' }, document.body);
    expect(isTypingTarget(el('textarea', {}, xterm))).toBe(true);
    expect(isTypingTarget(el('button', {}, document.body))).toBe(false);
    expect(isTypingTarget(el('input', { type: 'checkbox' }, document.body))).toBe(false);
    expect(isTypingTarget(el('textarea', { readonly: '' }, document.body))).toBe(false);
  });

  it('focus on a hidden desktop is as lost as focus on nothing', () => {
    const d = desktop('d1');
    d.input.focus();
    expect(focusIsLost(document.activeElement)).toBe(false);
    hide(d.content, true);
    expect(focusIsLost(document.activeElement)).toBe(true);
    d.input.blur();
    expect(focusIsLost(document.activeElement)).toBe(true);
  });

  it('a field disabled under the keyboard is as lost as nothing: it takes no key', () => {
    const d = desktop('d1');
    expect(focusIsLost(d.input)).toBe(false);
    d.input.disabled = true;
    expect(focusIsLost(d.input)).toBe(true);
  });
});

describe('rule a: switching desktops returns to where focus last was', () => {
  it('a switch lands at once — no frame in which a key is lost — on the remembered element', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    const d2 = desktop('d2', true);
    const b2 = block(d2.out, 'e2');
    let active = $state('d2');
    serve(store, 'd1', () => ({ kind: 'input' }), () => active === 'd1');
    serve(store, 'd2', () => ({ kind: 'input' }), () => active === 'd2');
    // The user was in a block header on d2 (not its command input).
    hide(d2.content, false);
    b2.header.focus();
    hide(d2.content, true);
    store.noteActiveDesktop('d2');
    store.noteActiveDesktop('d1');
    d1.input.focus();
    // Back to d2, synchronously as the switch is noted.
    hide(d1.content, true);
    hide(d2.content, false);
    active = 'd2';
    flushSync();
    store.noteActiveDesktop('d2');
    expect(document.activeElement).toBe(b2.header);
    // And to d1: its command input, where it was.
    hide(d2.content, true);
    hide(d1.content, false);
    active = 'd1';
    flushSync();
    store.noteActiveDesktop('d1');
    expect(document.activeElement).toBe(d1.input);
  });

  it('a remembered element that is gone falls back to the front\'s input', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    const d2 = desktop('d2');
    const b2 = block(d2.out, 'e2');
    serve(store, 'd2', () => ({ kind: 'input' }), () => true);
    b2.header.focus();
    b2.block.parentElement!.remove();
    store.noteActiveDesktop('d1');
    d1.input.focus();
    store.noteActiveDesktop('d2');
    expect(document.activeElement).toBe(d2.input);
  });

  it('focus in the desktop being left, outside its center (its editor), still follows the switch', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const editor = el('div', { class: 'cm-editor', tabindex: '0' }, d1.content);
    store.noteActiveDesktop('d1');
    editor.focus();
    store.noteActiveDesktop('d2');
    expect(store.current?.desktopId).toBe('d2');
  });
});

describe('rules b/c: automatic focus never takes the keyboard from the user', () => {
  it('an offer lands only from nowhere, or from inside what ended', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const b = block(d1.out, 'e1');
    const field = el('input', { type: 'text' }, document.body);
    field.focus();
    expect(store.offer('d1')).toBeNull();
    b.helper.focus();
    expect(store.offer('d1')).toBeNull(); // another terminal is somewhere the user types
    expect(store.offer('d1', { within: b.container })).not.toBeNull(); // the one that exited
    store.reset();
    b.helper.blur();
    expect(store.offer('d1')).not.toBeNull();
  });

  it('unlessTyping: from a button (the one that made the desktop), never from a field or a modal', () => {
    const store = createCenterFocus();
    desktop('d1');
    const button = el('button', {}, document.body);
    button.focus();
    expect(store.offer('d1')).toBeNull();
    expect(store.offer('d1', { unlessTyping: true })).not.toBeNull();
    store.reset();
    const rename = el('input', { type: 'text', class: 'tab-rename-input' }, document.body);
    rename.focus();
    expect(store.offer('d1', { unlessTyping: true })).toBeNull();
    const dialog = el('div', { role: 'dialog', 'aria-modal': 'true' }, document.body);
    el('button', {}, dialog).focus();
    expect(store.offer('d1', { unlessTyping: true })).toBeNull();
  });

  it('an offer never displaces the user\'s own request', () => {
    const store = createCenterFocus();
    const req = store.request('d2');
    expect(store.offer('d1')).toBeNull();
    expect(store.current?.seq).toBe(req?.seq);
  });

  it('an exited terminal hands the keyboard to the command input, not to itself', async () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const b = block(d1.out, 'e1');
    // The front still names the dead terminal until the store catches up.
    serve(store, 'd1', () => ({ kind: 'xterm', executionId: 'e1' }), () => true);
    b.helper.focus();
    store.handBack(b.container);
    flushSync();
    await until(() => document.activeElement === d1.input);
  });

  it('when the front changes and focus was left nowhere (a pane closed), the center offers itself', async () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    let spec = $state<CenterFocusSpec>({ kind: 'xterm', executionId: 'gone' });
    const field = el('input', { type: 'text' }, document.body);
    field.focus();
    serve(store, 'd1', () => spec, () => true);
    flushSync();
    expect(document.activeElement).toBe(field); // the user's field: left alone
    field.blur(); // the element holding focus went away: focus is left on the body
    spec = { kind: 'input' };
    flushSync();
    await until(() => document.activeElement === d1.input);
  });
});

describe('rule b: a terminal the user started', () => {
  it('takes the keyboard once, with what was typed into the input since the submit', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = ':q';
    const b = block(d1.out, 'e1');
    const claim = store.claimSpawn(b.container, { spawned: true });
    expect(claim).toMatchObject({ granted: true, typeahead: ':q' });
    expect(d1.input.value).toBe('');
    // Once: the next block on that desktop has no submit behind it.
    const other = block(d1.out, 'e2');
    expect(store.claimSpawn(other.container).granted).toBe(false);
  });

  it('keys typed after the claim, before the terminal took focus, follow it when it does', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const b = block(d1.out, 'e1');
    const claim = store.claimSpawn(b.container, { spawned: true });
    expect(claim).toMatchObject({ granted: true, typeahead: '' });
    // The xterm did not take focus yet: the user goes on typing into the input.
    d1.input.value = 'vim-cmd';
    b.helper.focus();
    expect(claim.takeTypeahead()).toBe('vim-cmd');
    expect(d1.input.value).toBe('');
    // Never from an input the user has gone back to type in.
    d1.input.focus();
    d1.input.value = 'my own';
    el('input', { type: 'text' }, document.body).focus();
    expect(claim.takeTypeahead()).toBe('');
    expect(d1.input.value).toBe('my own');
  });

  it('whatever puts the new program\'s terminal in front, it gets the text typed since the submit', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    const old = block(d1.out, 'e0');
    const typed: string[] = [];
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = 'early';
    // An older terminal is not the program the submit started: clicking into it moves nothing.
    old.helper.focus();
    expect(d1.input.value).toBe('early');
    // The new one gets it, through its sink, however it got the keyboard.
    const b = block(d1.out, 'e1');
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('early');
    expect(d1.input.value).toBe('');
  });

  it('a line typed after leaving the new program stays in the input when the keyboard goes back to the program', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const b = block(d1.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    const claim = store.claimSpawn(b.container, { spawned: true });
    b.helper.focus();
    // The user goes back to the input for the next command, then looks at the program again.
    d1.input.focus();
    d1.input.value = 'git push';
    b.helper.focus();
    expect(typed.join('')).toBe('');
    expect(claim.takeTypeahead()).toBe('');
    expect(d1.input.value).toBe('git push');
  });

  it('text typed while the program\'s block remounts still follows it: the user never left the program', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const first = block(d1.out, 'pending-1');
    first.helper.focus();
    first.container.remove();
    d1.input.focus();
    d1.input.value = 'early';
    const b = block(d1.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('early');
    expect(d1.input.value).toBe('');
  });

  /** A program just started on d1 whose block unmounts, then a line typed into the command input. */
  function blockTakenAway(): { store: ReturnType<typeof createCenterFocus>; d1: ReturnType<typeof desktop>; claim: SpawnClaim; later(ms: number): void } {
    let now = 1_000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const b = block(d1.out, 'e1');
    const claim = store.claimSpawn(b.container, { spawned: true });
    b.helper.focus();
    b.container.remove();
    store.handOverSpawn('d1', 'proc-1', { claim, pending: '', hadFocus: true });
    d1.input.focus();
    d1.input.value = 'git push';
    return { store, d1, claim, later: (ms) => { now += ms; } };
  }

  /** The program's block mounts again, as InlinePtyTerminal does it, and gets the keyboard. */
  function mountAgain(store: ReturnType<typeof createCenterFocus>, d1: ReturnType<typeof desktop>): string {
    const back = block(d1.out, 'e2');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(back.container, (data) => typed.push(data)));
    const adopted = store.adoptSpawn('d1', 'proc-1', back.container);
    if (!adopted) store.noteAttached(back.container);
    back.helper.focus();
    return typed.join('') + (adopted?.claim.takeTypeahead() ?? '');
  }

  // Docked, moved, another tab opened over it: the block is gone, and back once the user asks for it.
  it.each([1_500, 4_000, 8_000])('a line typed while the program was away %i ms stays in the input when it comes back', (ms) => {
    const { store, d1, later } = blockTakenAway();
    later(ms);
    expect(mountAgain(store, d1)).toBe('');
    expect(d1.input.value).toBe('git push');
  });

  it('a block back within moments of a redraw still gets what was typed for it, and leaving it again ends that', () => {
    const { store, d1, later } = blockTakenAway();
    later(200);
    expect(mountAgain(store, d1)).toBe('git push');
    d1.input.focus();
    d1.input.value = 'next';
    d1.out.querySelector<HTMLElement>('[data-execution-id="e2"] textarea')!.focus();
    expect(d1.input.value).toBe('next');
  });

  it('a redrawn block gets nothing typed after a later submit: that is for the program it starts', () => {
    const { store, d1, later } = blockTakenAway();
    d1.input.value = '';
    later(100);
    store.noteSubmit('d1');
    d1.input.value = 'early';
    later(100);
    expect(mountAgain(store, d1)).toBe('');
    expect(d1.input.value).toBe('early');
    // The new program still gets it.
    const b = block(d1.out, 'e3');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('early');
  });

  it('a program put away and back after a later command gets nothing typed after that one', () => {
    const { store, d1, claim, later } = blockTakenAway();
    mountAgain(store, d1);
    d1.input.focus();
    store.noteSubmit('d1'); // a plain command: it starts no terminal
    d1.input.value = 'echo next';
    later(500);
    // Docked and brought back at once: the tile hands its own claim on, as when a block is redrawn.
    store.handOverSpawn('d1', 'proc-1', { claim, pending: '', hadFocus: false });
    d1.out.querySelector('[data-execution-id="e2"]')!.remove();
    later(200);
    expect(mountAgain(store, d1)).toBe('');
    expect(d1.input.value).toBe('echo next');
  });

  it('a terminal a shell command started, redrawn after a later command, gets nothing typed after that one', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const first = block(d1.out, 'e1');
    expect(store.claimSpawn(first.container, { key: 'proc-1' }).granted).toBe(true);
    first.helper.focus();
    d1.input.focus();
    store.noteSubmit('d1'); // a plain command: it starts no terminal
    d1.input.value = 'echo next';
    first.container.remove(); // the desktop is split: the block mounts again
    const again = block(d1.out, 'e2');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(again.container, (data) => typed.push(data)));
    expect(store.claimSpawn(again.container, { key: 'proc-1' })).toMatchObject({ granted: false, typeahead: '' });
    again.helper.focus();
    expect(typed.join('')).toBe('');
    expect(d1.input.value).toBe('echo next');
  });

  it('a program that waited in the queue gets nothing typed after a later command', () => {
    let clock = 1_000;
    const store = createCenterFocus({ now: () => clock, doc: () => document });
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1'); // Start-Sleep 5; bash
    clock += 1_000;
    store.noteSubmit('d1'); // a plain command, submitted while it sleeps
    d1.input.value = 'echo next';
    clock += 4_000;
    const bash = block(d1.out, 'e1');
    expect(store.claimSpawn(bash.container, { key: 'proc-1', submittedAt: 1_000 })).toMatchObject({ granted: false, typeahead: '' });
    expect(d1.input.value).toBe('echo next');
    // The later one, if it is a program, still gets it.
    const later = block(d1.out, 'e2');
    expect(store.claimSpawn(later.container, { key: 'proc-2', submittedAt: 2_000 })).toMatchObject({ granted: true, typeahead: 'echo next' });
  });

  it('a shell opened with Split right while a program starts leaves the typing ahead to that program', () => {
    let clock = 1_000;
    const store = createCenterFocus({ now: () => clock, doc: () => document });
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = 'for the program';
    clock += 1_000;
    const shell = block(d1.out, 'e1');
    expect(store.claimSpawn(shell.container, { spawned: true, submittedAt: 2_000, untyped: true })).toMatchObject({ granted: false, typeahead: '' });
    expect(d1.input.value).toBe('for the program');
    const program = block(d1.out, 'e2');
    expect(store.claimSpawn(program.container, { spawned: true, submittedAt: 1_000 })).toMatchObject({ granted: true, typeahead: 'for the program' });
  });

  it('a new program is not taken for one put away just before it: it gets what is typed ahead', () => {
    const { store, d1, later } = blockTakenAway();
    d1.input.value = '';
    later(500);
    store.noteSubmit('d1');
    d1.input.value = 'hello';
    const b = block(d1.out, 'e3');
    expect(store.adoptSpawn('d1', null, b.container)).toBeNull();
    expect(store.claimSpawn(b.container, { spawned: true })).toMatchObject({ granted: true, typeahead: 'hello' });
  });

  it('a terminal attached while another program starts leaves the typing ahead to that one', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = 'early';
    const old = block(d1.out, 'e-old');
    store.noteAttached(old.container);
    old.helper.focus();
    expect(d1.input.value).toBe('early');
    const b = block(d1.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('early');
  });

  it('a docked terminal put back while another program starts does not get the text typed for that one', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = 'early';
    store.giveToAttach('d1', 'process:old');
    const b = block(d1.out, 'e-old');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('');
    expect(d1.input.value).toBe('early');
  });

  it('reads the text from the submitting process, not the field (which shows the new foreground)', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    let buffer = '';
    d1.input.focus();
    store.noteSubmit('d1', { read: () => buffer, clear: () => { buffer = ''; } });
    buffer = 'typed-ahead';
    d1.input.value = ''; // the field now renders the new program's (empty) buffer
    const b = block(d1.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(typed.join('')).toBe('typed-ahead');
    expect(buffer).toBe('');
  });

  it('hands the text over once, though the field still shows it until the next render', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    let buffer = '';
    d1.input.focus();
    store.noteSubmit('d1', { read: () => buffer, clear: () => { buffer = ''; } });
    buffer = 'once';
    d1.input.value = 'once'; // the field mirrors the buffer, and lags its clear
    const b = block(d1.out, 'e1');
    const claim = store.claimSpawn(b.container, { spawned: true });
    expect(claim.typeahead).toBe('once');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    b.helper.focus();
    expect(claim.takeTypeahead()).toBe('');
    expect(typed.join('')).toBe('');
  });

  it('a block that remounts while starting hands its claim and held keys to its replacement, once', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const first = block(d1.out, 'pending-1');
    const claim = store.claimSpawn(first.container, { spawned: true });
    store.handOverSpawn('d1', 'proc-1', { claim, pending: 'd-se', hadFocus: true });
    // Another process's block does not take it; the same process's does, once.
    expect(store.adoptSpawn('d1', 'proc-2')).toBeNull();
    expect(store.adoptSpawn('d1', 'proc-1')).toMatchObject({ pending: 'd-se', hadFocus: true });
    expect(store.adoptSpawn('d1', 'proc-1')).toBeNull();
  });

  it('a terminal the user asked to see back in the main panel takes the keyboard when its block mounts, once', () => {
    const store = createCenterFocus();
    store.giveToAttach('d1', 'proc-1');
    expect(store.adoptSpawn('d1', 'proc-2')).toBeNull();
    expect(store.adoptSpawn('d1', 'proc-1')).toMatchObject({ pending: '', hadFocus: true, claim: { granted: true } });
    expect(store.adoptSpawn('d1', 'proc-1')).toBeNull();
  });

  it('the docked tile handing its own claim on as it unmounts does not take back the keyboard the undock asked for', () => {
    // Undock into the main panel: the click asks for the keyboard, then the tile's block (which still
    // holds the claim the terminal was started with) unmounts and hands that on, with focus on the
    // card's button rather than in the tile. The block that mounts must still take the keyboard.
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    const tile = block(d1.out, 'tile');
    const claim = store.claimSpawn(tile.container, { spawned: true });
    store.giveToAttach('d1', 'proc-1');
    store.handOverSpawn('d1', 'proc-1', { claim, pending: 'ab', hadFocus: false });
    expect(store.adoptSpawn('d1', 'proc-1')).toMatchObject({ claim, pending: 'ab', hadFocus: true });

    // The other order keeps it too, and the tile's real claim over the bare grant.
    store.handOverSpawn('d1', 'proc-1', { claim, pending: 'cd', hadFocus: false });
    store.giveToAttach('d1', 'proc-1');
    expect(store.adoptSpawn('d1', 'proc-1')).toMatchObject({ claim, pending: 'cd', hadFocus: true });

    // Another process's hand-over still replaces it: only one block mounts next.
    store.giveToAttach('d1', 'proc-1');
    store.handOverSpawn('d1', 'proc-2', { claim, pending: '', hadFocus: false });
    expect(store.adoptSpawn('d1', 'proc-1')).toBeNull();
    expect(store.adoptSpawn('d1', 'proc-2')).toMatchObject({ hadFocus: false });
  });

  it('is refused when the user moved on since the submit, or the desktop is not on screen', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    el('input', { type: 'text' }, document.body).focus();
    expect(store.claimSpawn(block(d1.out, 'e1').container, { spawned: true }).granted).toBe(false);

    d1.input.focus();
    store.noteSubmit('d1');
    hide(d1.content, true);
    expect(store.claimSpawn(block(d1.out, 'e2').container, { spawned: true }).granted).toBe(false);
  });

  it('an attached block with no submit behind it (restore, a tmux pane) never takes it', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    expect(store.claimSpawn(block(d1.out, 'e1').container).granted).toBe(false);
    // A spawn with no submit (its own "Start again") may, from inside its block or from nowhere.
    const b = block(d1.out, 'e2');
    b.header.focus();
    expect(store.claimSpawn(b.container, { spawned: true }).granted).toBe(true);
    el('input', { type: 'text' }, document.body).focus();
    expect(store.claimSpawn(block(d1.out, 'e3').container, { spawned: true }).granted).toBe(false);
  });
});

describe('rule c: dialogs that appear on their own', () => {
  it('defer while the user is typing, and come forward on request', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    d1.input.focus();
    const dialog = el('div', { role: 'alertdialog', 'aria-modal': 'true' }, document.body);
    const deny = el('button', {}, dialog);
    expect(store.claimDialog(deny)).toBe(false);
    expect(document.activeElement).toBe(d1.input);
    expect(store.takeDeferredDialog()).toBe(true);
    expect(document.activeElement).toBe(deny);
  });

  it('take focus from nowhere or from a button', () => {
    const store = createCenterFocus();
    const dialog = el('div', { role: 'dialog', 'aria-modal': 'true' }, document.body);
    const ok = el('button', {}, dialog);
    expect(store.claimDialog(ok)).toBe(true);
    expect(document.activeElement).toBe(ok);
  });

  it('a deferred dialog does not hold up a desktop switch', async () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const d2 = desktop('d2');
    serve(store, 'd2', () => ({ kind: 'input' }), () => true);
    d1.input.focus();
    const dialog = el('div', { role: 'alertdialog', 'aria-modal': 'true' }, document.body);
    store.claimDialog(el('button', {}, dialog));
    store.request('d2');
    flushSync();
    await until(() => document.activeElement === d2.input);
  });
});

describe('rule d: layers the user opens take the keyboard; others do not', () => {
  it('a user open is claimed once; a restore or an agent\'s open is not', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const layer = el('div', { class: 'overlay-layer viewer-layer' }, d1.content);
    const body = el('div', { tabindex: '0' }, layer);
    d1.input.focus();
    store.noteOpen('d1', 'viewer');
    expect(store.claimOpen(body, 'viewer')).toBe(true);
    expect(store.claimOpen(body, 'viewer')).toBe(false);
    store.noteOpen('d1', 'viewer', false);
    expect(store.claimOpen(body, 'viewer')).toBe(false);
  });

  it('is refused when the user is typing somewhere else by the time it mounts', () => {
    const store = createCenterFocus();
    const d1 = desktop('d1');
    const layer = el('div', {}, d1.content);
    d1.input.focus();
    store.noteOpen('d1', 'editor');
    const b = block(d1.out, 'e1');
    b.helper.focus();
    expect(store.claimOpen(layer, 'editor')).toBe(false);
  });
});

describe('rule h: keys typed while focus is on its way are not lost', () => {
  it('are held while a request waits, and typed into the target when it lands', async () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    let mounted = $state(false);
    serve(store, 'd1', () => (mounted ? { kind: 'input' } : { kind: 'xterm', executionId: 'later' }), () => true);
    store.request('d1');
    flushSync();
    for (const k of ['l', 's']) expect(key(k).defaultPrevented).toBe(true);
    expect(key('a', { ctrlKey: true }).defaultPrevented).toBe(false); // a shortcut is not text
    mounted = true;
    flushSync();
    await until(() => document.activeElement === d1.input);
    expect(d1.input.value).toBe('ls');
  });

  it('go to a terminal through its sink, Enter as \\r', async () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    const b = block(d1.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    let ready = $state(false);
    serve(store, 'd1', () => ({ kind: 'xterm', executionId: ready ? 'e1' : 'nope' }), () => true);
    store.request('d1');
    flushSync();
    key('i'); key('x'); key('Enter');
    ready = true;
    flushSync();
    await until(() => typed.length > 0);
    expect(typed.join('')).toBe('ix\r');
    expect(document.activeElement).toBe(b.helper);
  });

  it('a capture\'s quiet switch keeps the user\'s place and keys for the desktop they are on', () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    const d2 = desktop('d2', true);
    let active = $state('d1');
    serve(store, 'd1', () => ({ kind: 'input' }), () => active === 'd1');
    serve(store, 'd2', () => ({ kind: 'input' }), () => active === 'd2');
    store.noteActiveDesktop('d1');
    d1.input.focus();
    // window.show d2 for a screenshot.
    store.noteQuietSwitch('d2');
    hide(d1.content, true);
    hide(d2.content, false);
    active = 'd2';
    flushSync();
    store.noteActiveDesktop('d2');
    expect(document.activeElement).not.toBe(d2.input);
    key('h'); key('i');
    // And back.
    hide(d2.content, true);
    hide(d1.content, false);
    active = 'd1';
    flushSync();
    store.noteActiveDesktop('d1');
    expect(document.activeElement).toBe(d1.input);
    expect(d1.input.value).toBe('hi');
    expect(d2.input.value).toBe('');
  });
});

describe('rule h: what was typed first reaches the program first', () => {
  /**
   * A tile: the new program is the front, so the command input is gone and focus is nowhere. The
   * owner offers the terminal the keyboard and waits for it, holding what is typed; the terminal's
   * own claim then focuses it, before the owner's next try.
   */
  function tileOnItsWay() {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    let buffer = '';
    d1.input.focus();
    store.noteSubmit('d1', { read: () => buffer, clear: () => { buffer = ''; } });
    let tile = $state(false);
    serve(store, 'd1', () => (tile ? { kind: 'xterm', executionId: 'e1' } : { kind: 'input' }), () => true);
    flushSync();
    const toTile = () => { tile = true; d1.input.blur(); d1.input.parentElement!.remove(); flushSync(); };
    const got: string[] = [];
    const mount = () => {
      const b = block(d1.out, 'e1');
      disposers.push(store.registerTypeSink(b.container, (data, paste) => got.push(paste ? `<${data}>` : data)));
      return b;
    };
    return { store, got, toTile, mount, typeIntoInput: (s: string) => { buffer += s; } };
  }

  function paste(text: string) {
    const e = new Event('paste', { bubbles: true, cancelable: true });
    Object.defineProperty(e, 'clipboardData', { value: { getData: (t: string) => (t === 'text/plain' ? text : '') } });
    (document.activeElement ?? document.body).dispatchEvent(e);
    return e;
  }

  it('keys held while focus was nowhere go in the moment the terminal has the keyboard, before the next key', async () => {
    const t = tileOnItsWay();
    t.toTile();
    for (const k of ['a', 'b', 'c']) expect(key(k).defaultPrevented).toBe(true);
    const b = t.mount();
    b.helper.focus(); // its own claim, not the owner's retry
    t.got.push('d'); // a key typed into the terminal itself
    expect(t.got.join('')).toBe('abcd');
    // The owner's retry has nothing left to add.
    await new Promise((r) => setTimeout(r, 300));
    expect(t.got.join('')).toBe('abcd');
  });

  it('the text typed into the command input goes before the keys held after it', () => {
    const t = tileOnItsWay();
    t.typeIntoInput('12');
    t.toTile();
    key('3');
    t.mount().helper.focus();
    t.got.push('4');
    expect(t.got.join('')).toBe('1234');
  });

  it('also when the terminal came long after the submit (a slow host)', () => {
    let now = 1_000_000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    install(store);
    const d1 = desktop('d1');
    d1.input.focus();
    store.noteSubmit('d1');
    d1.input.value = '12';
    now += 20_000;
    const b = block(d1.out, 'e1');
    const got: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => got.push(data)));
    const claim = store.claimSpawn(b.container, { spawned: true });
    expect(claim).toMatchObject({ granted: true, typeahead: '12' });
    d1.input.value = '3'; // typed after the claim, before the terminal took focus
    b.helper.focus();
    expect(got.join('')).toBe('3');
  });

  it('a paste is held in its place among the keys, and stays a paste', () => {
    const t = tileOnItsWay();
    t.toTile();
    key('a');
    expect(paste('two\nlines').defaultPrevented).toBe(true);
    key('b');
    t.mount().helper.focus();
    t.got.push('c');
    expect(t.got).toEqual(['a', '<two\nlines>', 'b', 'c']);
  });

  it('a held paste put into a field is text: its line breaks submit nothing', async () => {
    const store = createCenterFocus();
    install(store);
    const d1 = desktop('d1');
    let ready = $state(false);
    serve(store, 'd1', () => (ready ? { kind: 'input' } : { kind: 'xterm', executionId: 'later' }), () => true);
    store.request('d1');
    flushSync();
    const enters: string[] = [];
    d1.input.addEventListener('keydown', (e) => enters.push(e.key));
    paste('one\r\ntwo');
    ready = true;
    flushSync();
    await until(() => document.activeElement === d1.input);
    expect(d1.input.value).toBe('one\ntwo');
    expect(enters).toEqual([]);
  });

  it('a key pressed as the command input goes, before the owner has asked for anything, is held too', () => {
    const t = tileOnItsWay();
    t.typeIntoInput('1');
    // The input is gone and focus is on the body; the owner's offer has not run yet (it is an effect).
    document.querySelector<HTMLElement>('.command-input-slot')!.remove();
    expect(key('2').defaultPrevented).toBe(true);
    t.toTile();
    key('3');
    t.mount().helper.focus();
    t.got.push('4');
    expect(t.got.join('')).toBe('1234');
  });

  it('a key pressed into the command input as it is disabled for the new program is held, not lost', () => {
    const t = tileOnItsWay();
    t.typeIntoInput('1');
    // The new program has no session yet: the input is disabled, and still holds focus for a moment.
    const input = document.querySelector<HTMLTextAreaElement>('.command-input')!;
    input.disabled = true;
    expect(key('2').defaultPrevented).toBe(true);
    t.toTile();
    t.mount().helper.focus();
    t.got.push('3');
    expect(t.got.join('')).toBe('123');
  });

  it('focus somewhere else in the center is not the terminal: the held keys stay for it', () => {
    const t = tileOnItsWay();
    t.toTile();
    key('a');
    const b = t.mount();
    b.header.focus();
    expect(t.got).toEqual([]);
  });
});

describe('typeInto: keys that went astray on their way to where the user types', () => {
  it('types into a terminal through its sink, and into a field only while it has the focus', () => {
    const store = createCenterFocus();
    const d = desktop('a');
    const b = block(d.out, 'e1');
    const typed: string[] = [];
    disposers.push(store.registerTypeSink(b.container, (data) => typed.push(data)));
    d.input.focus();
    expect(store.typeInto(b.helper, 'a\r')).toBe(true);
    expect(typed).toEqual(['a\r']);
    expect(store.typeInto(d.input, 'xy\x7f')).toBe(true);
    expect(d.input.value).toBe('x');
    b.helper.focus();
    expect(store.typeInto(d.input, 'z')).toBe(false);
    expect(d.input.value).toBe('x');
  });

  it('refuses what takes no text, or is gone', () => {
    const store = createCenterFocus();
    const button = el('button', {}, document.body);
    button.focus();
    expect(store.typeInto(button, 'a')).toBe(false);
    expect(store.typeInto(document.createElement('textarea'), 'a')).toBe(false);
  });
});

describe('rule i: going to one terminal among several', () => {
  /** One console with two live terminals: the front's own spec is the newer one. */
  function twoAgents() {
    const store = createCenterFocus();
    install(store);
    const d = desktop('d1');
    const typed: Record<string, string> = { asking: '', other: '' };
    const add = (id: string) => {
      const b = block(d.out, id);
      disposers.push(store.registerTypeSink(b.container, (data) => { typed[id] += data; }));
      b.helper.addEventListener('keydown', (e) => { typed[id] += (e as KeyboardEvent).key; });
      return b;
    };
    serve(store, 'd1', () => ({ kind: 'xterm', executionId: 'other' }), () => true);
    return { store, d, typed, add };
  }

  it('the asking terminal takes the keyboard, not the newest one', () => {
    const { store, typed, add } = twoAgents();
    const asking = add('asking');
    const other = add('other');
    other.helper.focus();
    store.request('d1', { executionId: 'asking' });
    expect(document.activeElement).toBe(asking.helper);
    key('y');
    expect(typed).toEqual({ asking: 'y', other: '' });
  });

  it('until it is on screen no terminal is typed into; what was typed is its input', async () => {
    const { store, typed, add } = twoAgents();
    const other = add('other');
    other.helper.focus();
    store.request('d1', { executionId: 'asking' });
    key('y');
    expect(typed.other).toBe('');
    // Another terminal coming up meanwhile takes focus, not the keys.
    other.helper.focus();
    key('e');
    expect(typed.other).toBe('');
    const asking = add('asking');
    await until(() => document.activeElement === asking.helper);
    expect(typed).toEqual({ asking: 'ye', other: '' });
  });

  it('if it never comes, what was typed goes nowhere', () => {
    let now = 1_000;
    const store = createCenterFocus({ now: () => now, doc: () => document });
    install(store);
    const d = desktop('d1');
    const other = block(d.out, 'other');
    let typed = '';
    disposers.push(store.registerTypeSink(other.container, (data) => { typed += data; }));
    other.helper.focus();
    const req = store.request('d1', { executionId: 'asking' })!;
    key('y');
    now += CENTER_FOCUS_WAIT_MS + 1;
    expect(store.attempt(req, d.root, { kind: 'xterm', executionId: 'other' })).toBe('dropped');
    other.helper.focus();
    expect(typed).toBe('');
  });

  it('the desktop switch it caused does not take the keyboard back to where it last was there', () => {
    const { store, d, add } = twoAgents();
    const other = add('other');
    other.helper.focus();
    const from = desktop('d0');
    store.noteActiveDesktop('d0');
    from.input.focus();
    hide(from.content, true);
    store.request('d1', { executionId: 'asking' });
    store.noteActiveDesktop('d1');
    expect(document.activeElement).not.toBe(other.helper);
    expect(store.current?.spec).toEqual({ kind: 'xterm', executionId: 'asking' });
    expect(d.root.contains(document.activeElement)).toBe(false);
  });

  it('a click into another terminal is the user going there instead', () => {
    const { store, typed, add } = twoAgents();
    const other = add('other');
    store.request('d1', { executionId: 'asking' });
    other.helper.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    other.helper.focus();
    expect(store.current).toBeNull();
    key('l');
    expect(typed.other).toBe('l');
  });
});
