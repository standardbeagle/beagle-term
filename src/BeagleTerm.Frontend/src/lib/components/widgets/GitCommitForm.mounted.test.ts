// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import GitCommitForm from './GitCommitForm.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

/** Bounded poll: a render that never comes fails the test with what it was waiting for. */
async function waitFor(cond: () => boolean, what: string, ms = HANG_MS) {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error(`timed out waiting for ${what}`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

async function settle() {
  for (let i = 0; i < 5; i++) { await tick(); await Promise.resolve(); }
}

function render(props: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(GitCommitForm as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

async function type(input: HTMLTextAreaElement, text: string) {
  input.value = text;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await settle();
}

async function form(props: Record<string, unknown>) {
  const el = render({ stagedCount: 1, committing: false, ...props });
  await waitFor(() => !!el.querySelector('.commit-input'), 'the commit form');
  return {
    el,
    input: el.querySelector('.commit-input') as HTMLTextAreaElement,
    button: el.querySelector('.commit-btn') as HTMLButtonElement
  };
}

describe('GitCommitForm', () => {
  it('has a labelled input and a Commit button that waits for a message', async () => {
    const { input, button } = await form({ onCommit: vi.fn() });
    expect(input.getAttribute('aria-label')).toBe('Commit message');
    expect(button.textContent?.trim()).toBe('Commit');
    expect(button.disabled).toBe(true);
    await type(input, 'msg');
    expect(button.disabled).toBe(false);
  });

  it('Enter commits the trimmed message and clears it once the commit landed', async () => {
    const onCommit = vi.fn(async () => true);
    const { input } = await form({ onCommit });
    await type(input, '  add feature  ');
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await waitFor(() => input.value === '', 'the message to clear');
    expect(onCommit).toHaveBeenCalledWith('add feature');
  });

  it('Shift+Enter is a newline, not a commit', async () => {
    const onCommit = vi.fn();
    const { input } = await form({ onCommit });
    await type(input, 'subject');
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', shiftKey: true, bubbles: true }));
    await settle();
    expect(onCommit).not.toHaveBeenCalled();
  });

  it('a commit the caller reports as failed keeps the message', async () => {
    const onCommit = vi.fn(async () => false);
    const { input, button } = await form({ onCommit });
    await type(input, 'keep me');
    button.click();
    await waitFor(() => onCommit.mock.calls.length === 1, 'onCommit');
    await settle();
    expect(input.value).toBe('keep me');
  });

  it('Enter with nothing staged does not commit (the button is disabled for the same reason)', async () => {
    const onCommit = vi.fn();
    const { input, button } = await form({ onCommit, stagedCount: 0 });
    await type(input, 'msg');
    expect(button.disabled).toBe(true);
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await settle();
    expect(onCommit).not.toHaveBeenCalled();
    expect(input.value).toBe('msg');
  });

  it('committing and disabled both lock the form', async () => {
    const a = await form({ onCommit: vi.fn(), committing: true });
    expect(a.input.disabled).toBe(true);
    expect(a.button.textContent?.trim()).toBe('...');
    await unmount(mounted!); mounted = null; host?.remove();

    const b = await form({ onCommit: vi.fn(), disabled: true });
    expect(b.input.disabled).toBe(true);
    expect(b.button.disabled).toBe(true);
  });
});
