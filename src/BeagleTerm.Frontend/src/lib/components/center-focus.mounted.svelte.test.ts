// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

/**
 * Coming back to a desktop puts the keyboard in its foreground process — the complaint was that
 * going back to the dock left an agent in the center without focus. These mount the real pieces
 * a way back is made of (the dock card, the agent chat shell, the Inbox act) against a center
 * shaped as Terminal.svelte renders it, served by the real center-focus owner.
 */

// Mounts real components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ openNode: vi.fn(), refused: null as string | null }));

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected'
}));
vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: () => undefined, notification: () => undefined, nameOf: () => undefined, placeOf: () => undefined, statusCell: () => undefined }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: { get: () => undefined, watch: () => () => {} }
}));
vi.mock('$lib/stores/attention.svelte', () => ({
  attentionStore: { request: vi.fn(), clear: vi.fn(), noteWindowFocus: vi.fn() }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {}, interruptions: [] }
}));
// The Inbox act's other destinations are not under test.
vi.mock('$lib/utils/rail-open', () => ({ openNode: (...a: unknown[]) => h.openNode(...a) }));
vi.mock('$lib/stores/show-terminal', async (orig) => ({
  ...(await orig<typeof import('$lib/stores/show-terminal')>()), pressShowTerminal: async () => h.refused
}));
vi.mock('$lib/stores/server-replace-prompt.svelte', () => ({ serverReplacePromptStore: {} }));
vi.mock('$lib/stores/turn-outcomes.svelte', () => ({ turnOutcomes: { settle: vi.fn() } }));
vi.mock('$lib/utils/connection-summary', () => ({ performHostAct: vi.fn() }));

import { mount, unmount, tick, flushSync } from 'svelte';
import DockCard from './DockCard.svelte';
import AiChat from './AiChat.svelte';
import { createAiChatSession } from '$lib/stores/ai-chat.svelte';
import { centerFocus, serveCenterFocus } from '$lib/stores/center-focus.svelte';
import { performInboxAct } from '$lib/utils/inbox-open';
import { planView } from '$lib/stores/plan-view.svelte';
import type { CenterFocusSpec } from '$lib/utils/center-focus';
import { HANG_MS } from '../../test-setup/test-timeouts';

const mounted: Record<string, unknown>[] = [];
const disposers: (() => void)[] = [];

function el<K extends keyof HTMLElementTagNameMap>(tag: K, attrs: Record<string, string> = {}, parent?: Element) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) e.setAttribute(k, v);
  parent?.appendChild(e);
  return e;
}

/** A desktop's center with a hidden command bar (a terminal or chat is in front). */
function center(desktopId: string): HTMLElement {
  const root = el('div', { class: 'terminal', 'data-center-root': desktopId }, document.body);
  el('div', { class: 'output-container' }, root);
  const slot = el('div', { class: 'command-input-slot input-hidden' }, root);
  el('textarea', {}, slot);
  return root;
}

function addXterm(root: HTMLElement, executionId: string): HTMLTextAreaElement {
  const slot = el('div', { class: 'exec-slot' }, root.querySelector('.output-container')!);
  const block = el('div', { 'data-execution-id': executionId }, slot);
  return el('textarea', { class: 'xterm-helper-textarea' }, el('div', { class: 'xterm' }, block));
}

/** The real chat shell, mounted into its agent pane as OverlayStack moves it there. */
function mountChat(root: HTMLElement, processId: string) {
  const host = el('div', { class: 'agent-host', 'data-process-id': processId }, root.querySelector('.output-container')!);
  const session = createAiChatSession();
  session.open({});
  session.isConnected = true;
  mounted.push(mount(AiChat as never, {
    target: host,
    props: {
      session,
      provider: { title: 'Claude', icon: '*', assistantLabel: 'Claude', accentColor: 'accent', emptyStateText: '' },
      onSetup: () => () => {},
      onSendMessage: () => {}
    }
  }) as Record<string, unknown>);
  return { host, session };
}

let active = $state('d1');

function serve(desktopId: string, spec: () => CenterFocusSpec) {
  disposers.push($effect.root(() => {
    serveCenterFocus({
      desktopId: () => desktopId,
      isActive: () => active === desktopId,
      root: () => document.querySelector(`[data-center-root="${desktopId}"]`),
      spec
    });
  }));
}

async function until(cond: () => boolean, ms = HANG_MS): Promise<void> {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error('timed out waiting for focus');
    await new Promise((r) => setTimeout(r, 10));
  }
}

beforeEach(() => {
  document.body.innerHTML = '';
  centerFocus.reset();
  active = 'd1';
  flushSync();
});

afterEach(async () => {
  while (disposers.length) disposers.pop()!();
  while (mounted.length) await unmount(mounted.pop()!);
  h.openNode.mockReset();
});

describe('the way back puts the keyboard in the center agent', () => {
  it('returning from the Inbox lens: opening an item focuses the agent terminal, not the rail', async () => {
    const rail = el('nav', { class: 'rail' }, document.body);
    const item = el('button', { class: 'inbox-item' }, rail);
    const root = center('d1');
    const xterm = addXterm(root, 'e-agy');
    serve('d1', () => ({ kind: 'xterm', executionId: 'e-agy' }));
    item.focus();

    // App's focusWork, which the Inbox passes as its focusWork.
    performInboxAct(
      { act: 'open', ref: { to: 'process', desktopId: 'd1', processId: 'p-agy' } } as never,
      { focusWork: () => centerFocus.request('d1') }
    );

    expect(h.openNode).toHaveBeenCalled();
    await until(() => document.activeElement === xterm);
  });

  it('Ctrl+Enter (open-and-stay) keeps the rail focused', async () => {
    const item = el('button', {}, el('nav', {}, document.body));
    const root = center('d1');
    addXterm(root, 'e1');
    serve('d1', () => ({ kind: 'xterm', executionId: 'e1' }));
    item.focus();
    performInboxAct(
      { act: 'open', ref: { to: 'process', desktopId: 'd1', processId: 'p1' } } as never,
      { focusWork: () => centerFocus.request('d1'), stay: true }
    );
    await new Promise((r) => setTimeout(r, 150));
    expect(document.activeElement).toBe(item);
  });

  it('Ctrl+Enter on a terminal to show takes the planning page away, but only once the terminal is shown', async () => {
    const focusWork = vi.fn();
    const say = vi.fn();
    const act = { act: 'show-terminal', daemonProcessId: 'p1' } as never;
    planView.open('overview');
    h.refused = 'It is on no desktop.';
    performInboxAct(act, { focusWork, say, stay: true });
    await until(() => say.mock.calls.length === 1);
    expect(planView.isOpen).toBe(true);
    h.refused = null;
    performInboxAct(act, { focusWork, say, stay: true });
    await until(() => !planView.isOpen);
    expect(focusWork).not.toHaveBeenCalled();
  });

  it('undocking from a dock card focuses the agent chat, even though the chat mounts after the click', async () => {
    const dock = el('aside', { class: 'dock' }, document.body);
    const root = center('d1');
    serve('d1', () => ({ kind: 'chat', processId: 'agent-1' }));
    mounted.push(mount(DockCard, {
      target: dock,
      props: {
        process: { id: 'agent-1', name: 'claude', type: 'agent', state: 'running' },
        isForeground: false,
        executing: false,
        collapsed: false,
        // App.handleProcessForeground: foreground (which undocks), then the center.
        onUndock: () => centerFocus.request('d1')
      }
    } as never) as Record<string, unknown>);
    await tick();

    // The card itself: a click on it undocks.
    const card = dock.querySelector<HTMLElement>('[data-testid="dock-card"]')!;
    card.querySelector<HTMLElement>('.dock-open')!.focus();
    card.click();
    await new Promise((r) => setTimeout(r, 150));
    // The chat body moves into its pane only now.
    mountChat(root, 'agent-1');
    await until(() => document.activeElement === root.querySelector('.agent-host textarea'));
  });

  it('switching desktops focuses the new desktop\'s agent, not the old one\'s', async () => {
    const r1 = center('d1');
    const old = addXterm(r1, 'e-old');
    const r2 = center('d2');
    serve('d1', () => ({ kind: 'xterm', executionId: 'e-old' }));
    serve('d2', () => ({ kind: 'chat', processId: 'agent-2' }));
    mountChat(r2, 'agent-2');
    await tick();
    centerFocus.noteActiveDesktop('d1');
    old.focus();

    // Ctrl+Tab: App's effect reports the switch.
    active = 'd2';
    centerFocus.noteActiveDesktop('d2');
    flushSync();
    await until(() => document.activeElement === r2.querySelector('.agent-host textarea'));
  });

  it('a chat mid-turn still takes the keyboard: its root, where Ctrl+C is handled', async () => {
    const root = center('d1');
    const { session } = mountChat(root, 'agent-1');
    session.isProcessing = true;
    flushSync();
    await tick();
    serve('d1', () => ({ kind: 'chat', processId: 'agent-1' }));
    centerFocus.request('d1');
    flushSync();
    const chat = root.querySelector('.ai-chat');
    await until(() => document.activeElement === chat || document.activeElement === root.querySelector('.agent-host textarea'));
    // Whichever the shell allows, focus is inside the agent, not on the page body.
    expect(root.querySelector('.agent-host')!.contains(document.activeElement)).toBe(true);
  });
});
