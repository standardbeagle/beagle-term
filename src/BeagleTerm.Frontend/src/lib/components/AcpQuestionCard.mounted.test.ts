// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

const { opened } = vi.hoisted(() => ({ opened: [] as unknown[][] }));
vi.mock('$lib/stores/link-open.svelte', () => ({
  openLink: (...args: unknown[]) => { opened.push(args); return Promise.resolve(); }
}));

import { mount, unmount, flushSync } from 'svelte';
import AcpQuestionCard from './AcpQuestionCard.svelte';
import type { AcpElicitation } from '$lib/utils/acp-elicitation';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  opened.length = 0;
  document.body.innerHTML = '';
});

function render(elicitation: AcpElicitation) {
  const onAnswer = vi.fn();
  const onCancel = vi.fn();
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(AcpQuestionCard, { target, props: { elicitation, onAnswer, onCancel } });
  flushSync();
  return { target, onAnswer, onCancel };
}

const agyQuestion: AcpElicitation = {
  mode: 'form',
  message: 'The agent has a question.',
  requestedSchema: {
    type: 'object',
    properties: {
      q1: { type: 'string', title: 'Which color do you prefer?', oneOf: [{ const: '1', title: 'red' }, { const: '2', title: 'blue' }] },
      q1_other: { type: 'string', title: 'Other' }
    }
  }
};

describe('AcpQuestionCard', () => {
  it('answers a form question with the chosen value', () => {
    const { target, onAnswer } = render(agyQuestion);
    expect(target.textContent).toContain('Which color do you prefer?');
    const blue = [...target.querySelectorAll<HTMLInputElement>('input[type="radio"]')].find((r) => r.value === '2')!;
    blue.checked = true;
    blue.dispatchEvent(new Event('change', { bubbles: true }));
    flushSync();
    target.querySelector<HTMLButtonElement>('[data-testid="acp-question-submit"]')!.click();
    flushSync();
    expect(onAnswer).toHaveBeenCalledWith('accept', { q1: '2' });
  });

  it('does not send a form with a required answer missing, and says which', () => {
    const { target, onAnswer } = render({
      mode: 'form', message: 'Pick one',
      requestedSchema: { type: 'object', properties: { pick: { type: 'string', enum: ['a', 'b'] } }, required: ['pick'] }
    });
    target.querySelector<HTMLButtonElement>('[data-testid="acp-question-submit"]')!.click();
    flushSync();
    expect(onAnswer).not.toHaveBeenCalled();
    expect(target.querySelector('[data-testid="acp-question-problem"]')?.textContent).toMatch(/pick/);
  });

  it('names each field for your own words after its question', () => {
    const own = (question: string) => ({ type: 'string', title: 'Other', description: `Optional free-form answer to: ${question}` });
    const { target } = render({
      mode: 'form', message: 'The agent has 2 questions.',
      requestedSchema: { type: 'object', properties: { a: own('Which storage?'), b: own('Which currency?') } }
    });
    expect([...target.querySelectorAll('textarea')].map((t) => t.getAttribute('aria-label'))).toEqual([
      'Other. Optional free-form answer to: Which storage?', 'Other. Optional free-form answer to: Which currency?'
    ]);
  });

  it('leaves Enter in a text field to the field', () => {
    const { target, onAnswer } = render(agyQuestion);
    target.querySelector('textarea')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    expect(onAnswer).not.toHaveBeenCalled();
  });

  it('declines and cancels as separate answers', () => {
    const { target, onAnswer, onCancel } = render(agyQuestion);
    target.querySelector<HTMLButtonElement>('[data-testid="acp-question-decline"]')!.click();
    expect(onAnswer).toHaveBeenCalledWith('decline');
    [...target.querySelectorAll('button')].find((b) => b.textContent === 'Cancel')!.click();
    expect(onCancel).toHaveBeenCalled();
  });

  it('shows a URL request with its site, opens it in the browser, and accepts on Done', () => {
    const { target, onAnswer } = render({
      mode: 'url', message: 'Sign in to continue', url: 'https://example.com/device', site: 'example.com'
    });
    expect(target.textContent).toContain('example.com');
    [...target.querySelectorAll('button')].find((b) => b.textContent === 'Open page')!.click();
    expect(opened[0]).toEqual(['https://example.com/device', {}, 'system']);
    target.querySelector<HTMLButtonElement>('[data-testid="acp-question-done"]')!.click();
    expect(onAnswer).toHaveBeenCalledWith('accept');
  });
});
