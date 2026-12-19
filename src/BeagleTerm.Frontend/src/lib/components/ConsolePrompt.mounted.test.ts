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

vi.mock('$lib/stores/rpc', () => ({ tryRequest: vi.fn() }));

import { mount, unmount, tick } from 'svelte';
import { tryRequest } from '$lib/stores/rpc';
import ConsolePrompt from './ConsolePrompt.svelte';
import { consolePrompts, type ConsolePromptWire } from '$lib/stores/console-prompts.svelte';

const SECRET = 'ghp_never-kept';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function settle() {
  for (let i = 0; i < 4; i++) { await tick(); await Promise.resolve(); }
}

function wire(over: Partial<ConsolePromptWire> = {}): ConsolePromptWire {
  return {
    promptId: 'p1', sessionId: 'sm-1', executionId: 'ex-1', kind: 'fields',
    fields: [{ name: 'token', label: 'token', secure: true }],
    ...over
  };
}

async function render(w: ConsolePromptWire) {
  consolePrompts.opened(w);
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConsolePrompt, { target: host, props: { promptId: w.promptId } });
  await settle();
  return host;
}

function key(el: Element, k: string, init: KeyboardEventInit = {}) {
  el.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true, ...init }));
}

beforeEach(() => {
  consolePrompts.resetForTest();
  vi.mocked(tryRequest).mockReset();
  vi.mocked(tryRequest).mockResolvedValue({ ok: true, value: { answered: true } } as never);
});

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
});

describe('ConsolePrompt', () => {
  it('masks a secure field, sends it on Enter, and keeps it nowhere', async () => {
    const el = await render(wire());
    const input = el.querySelector<HTMLInputElement>('[data-testid="console-prompt-secure"]')!;
    expect(input.type).toBe('password');
    expect(el.textContent).toContain('token');

    input.value = SECRET;
    key(input, 'Enter');
    await settle();

    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', {
      sessionManagerId: 'sm-1', promptId: 'p1', values: { token: SECRET }
    });
    expect(input.value).toBe('');
    expect(JSON.stringify(consolePrompts.all)).not.toContain(SECRET);
  });

  it('shows what the daemon says once closed, never an input', async () => {
    const el = await render(wire());
    consolePrompts.closed('p1', 'answered', 'token: [hidden input]');
    await settle();
    expect(el.querySelector('input')).toBeNull();
    expect(el.querySelector('[data-testid="console-prompt-display"]')?.textContent).toBe('token: [hidden input]');
  });

  it('Esc cancels', async () => {
    const el = await render(wire());
    key(el.querySelector('input')!, 'Escape');
    await settle();
    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', { sessionManagerId: 'sm-1', promptId: 'p1', cancel: true });
  });

  it('Ctrl+C cancels', async () => {
    const el = await render(wire());
    key(el.querySelector('input')!, 'c', { ctrlKey: true });
    await settle();
    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', { sessionManagerId: 'sm-1', promptId: 'p1', cancel: true });
  });

  it('a plain field starts from its default and sends what was typed', async () => {
    const el = await render(wire({ fields: [{ name: 'name', label: 'name', secure: false, defaultValue: 'Ada' }] }));
    const input = el.querySelector<HTMLInputElement>('[data-testid="console-prompt-input"]')!;
    expect(input.type).toBe('text');
    expect(input.value).toBe('Ada');
    key(input, 'Enter');
    await settle();
    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', { sessionManagerId: 'sm-1', promptId: 'p1', values: { name: 'Ada' } });
  });

  it('a choice is answered by its button or its hotkey', async () => {
    const el = await render(wire({
      kind: 'choice', fields: [], message: 'Continue?',
      choices: [{ label: '&Yes' }, { label: '&No' }], defaultChoices: [0]
    }));
    const buttons = el.querySelectorAll<HTMLButtonElement>('[data-testid="console-prompt-choice"]');
    expect([...buttons].map((b) => b.textContent)).toEqual(['Yes', 'No']);
    key(buttons[0], 'n');
    await settle();
    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', { sessionManagerId: 'sm-1', promptId: 'p1', choices: [1] });
  });

  it("many choices (the smart cd's zi) are a list: label and help per row, Up/Down move, a digit answers", async () => {
    const el = await render(wire({
      kind: 'choice', fields: [], caption: 'Smart cd', message: "Which directory did you mean by 'agnt'?",
      choices: [
        { label: '&1 ~/work/core/agnt', helpMessage: 'project agnt · frecency 12' },
        { label: '&2 ~/work/core/agnt-wt', helpMessage: 'project agnt · frecency 10' },
        { label: '&3 devbox:/home/u/agnt', helpMessage: 'project agnt · on devbox' },
        { label: '&4 ~/old/agnt', helpMessage: 'frecency 1' }
      ],
      defaultChoices: [0]
    }));
    const list = el.querySelector('[data-testid="console-prompt-choices"]')!;
    expect(list.classList.contains('list')).toBe(true);
    expect(list.getAttribute('role')).toBe('listbox');
    const rows = el.querySelectorAll<HTMLButtonElement>('[data-testid="console-prompt-choice"]');
    expect([...rows].map((r) => r.querySelector('.choice-label')?.textContent)).toEqual([
      '1 ~/work/core/agnt', '2 ~/work/core/agnt-wt', '3 devbox:/home/u/agnt', '4 ~/old/agnt'
    ]);
    expect(rows[2].querySelector('.choice-help')?.textContent).toBe('project agnt · on devbox');
    expect(document.activeElement).toBe(rows[0]);
    key(rows[0], 'ArrowDown');
    expect(document.activeElement).toBe(rows[1]);
    key(rows[1], 'ArrowUp');
    key(rows[0], 'ArrowUp');
    expect(document.activeElement).toBe(rows[3]); // wraps
    key(rows[3], '3');
    await settle();
    expect(tryRequest).toHaveBeenCalledWith('sm:prompt-answer', { sessionManagerId: 'sm-1', promptId: 'p1', choices: [2] });
  });

  it('a short question stays a row of buttons', async () => {
    const el = await render(wire({ kind: 'choice', fields: [], choices: [{ label: '&Yes' }, { label: '&No' }] }));
    expect(el.querySelector('[data-testid="console-prompt-choices"]')!.classList.contains('list')).toBe(false);
  });

  it('a refused answer leaves the prompt open with the reason; a gone one closes it', async () => {
    vi.mocked(tryRequest).mockResolvedValueOnce({
      ok: false, error: Object.assign(new Error('An answer is limited'), { payload: { code: 'invalid' } })
    } as never);
    const el = await render(wire());
    const input = el.querySelector<HTMLInputElement>('input')!;
    input.value = 'x';
    key(input, 'Enter');
    await settle();
    expect(consolePrompts.get('p1')?.state).toBe('open');
    expect(el.textContent).toContain('An answer is limited');

    vi.mocked(tryRequest).mockResolvedValueOnce({
      ok: false, error: Object.assign(new Error('gone'), { payload: { code: 'prompt-gone' } })
    } as never);
    key(el.querySelector('input')!, 'Enter');
    await settle();
    expect(consolePrompts.get('p1')?.state).toBe('closed');
  });
});
