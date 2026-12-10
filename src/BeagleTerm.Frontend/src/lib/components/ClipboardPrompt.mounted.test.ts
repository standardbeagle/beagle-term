// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  current: null as null | {
    kind: 'read' | 'write'; preview?: string; truncated?: boolean;
    placement?: 'in-place' | 'dialog'; askerEl?: Element | null;
  },
  answer: vi.fn(),
  claimDialog: vi.fn()
}));

vi.mock('$lib/stores/center-focus.svelte', () => ({
  centerFocus: { claimDialog: (...a: unknown[]) => h.claimDialog(...a), releaseDialog: vi.fn() }
}));
// The asking terminal is on screen whenever it is in the document (happy-dom has no layout).
vi.mock('$lib/utils/question-placement', () => ({ isOnScreen: (el: Element | null) => !!el?.isConnected }));

vi.mock('$lib/stores/clipboard-prompt.svelte', () => ({
  clipboardPrompt: {
    get current() { return h.current; },
    answer: (...a: unknown[]) => h.answer(...a)
  }
}));

import { mount, unmount, tick } from 'svelte';
import ClipboardPrompt from './ClipboardPrompt.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function pressEscape(): KeyboardEvent {
  const e = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
  document.body.dispatchEvent(e);
  return e;
}

beforeEach(async () => {
  h.current = null;
  h.claimDialog.mockClear();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ClipboardPrompt, { target: host } as never) as Record<string, unknown>;
  await tick();
  h.answer.mockClear();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

describe('ClipboardPrompt Escape', () => {
  it('leaves Escape alone when no question is showing, so every other dialog can close', () => {
    const e = pressEscape();
    expect(e.defaultPrevented).toBe(false);
    expect(h.answer).not.toHaveBeenCalled();
  });

  it('refuses the question on screen', () => {
    h.current = { kind: 'read', placement: 'dialog' };
    const e = pressEscape();
    expect(e.defaultPrevented).toBe(true);
    expect(h.answer).toHaveBeenCalledWith(false);
  });
});

describe('ClipboardPrompt asked of a terminal on screen', () => {
  let terminal: HTMLElement;
  let typing: HTMLTextAreaElement;

  beforeEach(() => {
    // The user is typing in another terminal; the asking one is on screen beside it.
    terminal = document.createElement('div');
    typing = document.createElement('textarea');
    document.body.append(terminal, typing);
    typing.focus();
  });
  afterEach(() => {
    terminal.remove();
    typing.remove();
  });

  async function ask() {
    h.current = { kind: 'read', placement: 'in-place', askerEl: terminal };
    // Remount so the derived question is read afresh.
    if (mounted) unmount(mounted);
    mounted = mount(ClipboardPrompt, { target: host! } as never) as Record<string, unknown>;
    await tick();
    await tick();
    h.answer.mockClear(); // the remount's unmount refused the (absent) previous question
  }

  it('opens no dialog and takes no focus: the keyboard stays where the user is typing', async () => {
    await ask();
    expect(document.querySelector('[role="alertdialog"]')).toBeNull();
    expect(document.querySelector('.scrim')).toBeNull();
    const card = document.querySelector<HTMLElement>('[data-testid="clipboard-question"]');
    expect(card?.dataset.placement).toBe('in-place');
    expect(card?.textContent).toContain('read your clipboard');
    expect(h.claimDialog).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(typing);
  });

  it('leaves Escape to the terminal the user is in, and answers it only from the card', async () => {
    await ask();
    const outside = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    typing.dispatchEvent(outside);
    expect(outside.defaultPrevented).toBe(false);
    expect(h.answer).not.toHaveBeenCalled();

    const deny = document.querySelector<HTMLButtonElement>('[data-testid="clipboard-question"] button')!;
    const inside = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    deny.dispatchEvent(inside);
    expect(inside.defaultPrevented).toBe(true);
    expect(h.answer).toHaveBeenCalledWith(false);
  });

  it('keeps the dialog, and its focus claim, for a terminal that is not on screen', async () => {
    h.current = { kind: 'read', placement: 'dialog', askerEl: terminal };
    if (mounted) unmount(mounted);
    mounted = mount(ClipboardPrompt, { target: host! } as never) as Record<string, unknown>;
    await tick();
    await tick();
    expect(document.querySelector('[role="alertdialog"]')).not.toBeNull();
    expect(h.claimDialog).toHaveBeenCalled();
  });
});
