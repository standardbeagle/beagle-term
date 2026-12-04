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
import { send } from '$lib/stores/messages';
import Widget from './StdinPromptWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  vi.mocked(send).mockClear();
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

async function typeAndSubmit(el: HTMLElement, value: string) {
  const input = el.querySelector('.prompt-input') as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input', { bubbles: true }));
  await tick();
  (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
  await tick();
}

describe('StdinPromptWidget', () => {
  it('sends the answer, newline-terminated, to the prompting PTY and clears the field', async () => {
    const el = render({ processId: 'pty-7', promptText: 'Password: ' });
    await until(() => text(el).includes('Password:'), 'the prompt');
    const input = el.querySelector('.prompt-input') as HTMLInputElement;
    // The prompt names the field for assistive tech; the placeholder alone does not.
    expect(input.getAttribute('aria-label')).toBe('Password:');

    await typeAndSubmit(el, 'hunter2');
    expect(send).toHaveBeenCalledWith('pty:input', { sessionId: 'pty-7', input: 'hunter2\n' });
    await until(() => input.value === '', 'the field to clear');
  });

  it('an empty answer is not sent', async () => {
    const el = render({ processId: 'pty-7' });
    await until(() => text(el).includes('Waiting for input'), 'the default prompt');
    await typeAndSubmit(el, '');
    expect(send).not.toHaveBeenCalled();
  });

  it('with no process to answer, nothing is sent', async () => {
    const el = render({});
    await until(() => text(el).includes('Waiting for input'), 'the default prompt');
    await typeAndSubmit(el, 'y');
    expect(send).not.toHaveBeenCalled();
  });
});
