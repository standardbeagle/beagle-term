// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL components; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ placement: 'in-place' as 'in-place' | 'dialog', claimDialog: vi.fn() }));
vi.mock('$lib/utils/question-placement', () => ({ placeQuestion: () => h.placement }));
vi.mock('$lib/stores/center-focus.svelte', () => ({
  centerFocus: { claimDialog: (...a: unknown[]) => h.claimDialog(...a), releaseDialog: vi.fn() }
}));

import { mount, unmount, tick } from 'svelte';
import QuestionDialog from './QuestionDialog.svelte';
import PermissionDialog from './PermissionDialog.svelte';

/**
 * A `/claude` chat's question and permission prompt: asked of a chat on screen, they wait at the
 * bottom of the chat (its ring lit) and never take the keyboard; off screen they are the dialog they
 * were (question-placement.ts decides which).
 */
let chat: HTMLElement;
let typing: HTMLTextAreaElement;
let mounted: Record<string, unknown> | null = null;

beforeEach(() => {
  h.claimDialog.mockClear();
  chat = document.createElement('div');
  chat.className = 'ai-chat';
  typing = document.createElement('textarea');
  document.body.append(chat, typing);
  typing.focus();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  chat.remove();
  typing.remove();
});

const cases = [
  {
    name: 'QuestionDialog',
    mount: () => mount(QuestionDialog, { target: chat, props: { question: { question: 'Which branch?', requestId: 'q', input: {}, questions: [{ question: 'Which branch?', options: [], multiSelect: false }] }, onSubmit: vi.fn(), onCancel: vi.fn() } } as never),
    selector: '.question-overlay'
  },
  {
    name: 'PermissionDialog',
    mount: () => mount(PermissionDialog, { target: chat, props: { request: { tool: 'Bash', input: {}, description: 'rm -rf build' }, onApprove: vi.fn(), onDeny: vi.fn() } } as never),
    selector: '.permission-overlay'
  }
];

describe.each(cases)('$name', ({ mount: open, selector }) => {
  it('on screen: no dialog, nothing claims focus, the user keeps typing where they were', async () => {
    h.placement = 'in-place';
    mounted = open() as Record<string, unknown>;
    await tick();
    const el = chat.querySelector<HTMLElement>(selector)!;
    expect(el.dataset.placement).toBe('in-place');
    expect(el.getAttribute('role')).toBe('group');
    expect(el.classList.contains('in-place')).toBe(true);
    expect(document.querySelector('[role="dialog"]')).toBeNull();
    expect(h.claimDialog).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(typing);
  });

  it('off screen: the dialog it was, claiming focus as before', async () => {
    h.placement = 'dialog';
    mounted = open() as Record<string, unknown>;
    await tick();
    const el = chat.querySelector<HTMLElement>(selector)!;
    expect(el.dataset.placement).toBe('dialog');
    expect(el.getAttribute('role')).toBe('dialog');
    expect(h.claimDialog).toHaveBeenCalledTimes(1);
  });
});
