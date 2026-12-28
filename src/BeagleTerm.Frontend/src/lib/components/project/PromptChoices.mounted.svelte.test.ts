// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, tick, unmount } from 'svelte';
import { PROMPT_SETTLE_MS, type PromptAnswerResult } from '$lib/utils/prompt-answer';
import type { ProjectPrompt, PromptChoice } from '$lib/types/project-summary';
import PromptChoices from './PromptChoices.svelte';

const trust = (id = 'q1'): ProjectPrompt => ({
  id, question: 'Trust this folder?', detail: ['/w/app'],
  choices: [
    { index: 1, label: 'Yes, I trust this folder', note: null, title: 'Trust folder', effect: 'Claude can change files.' },
    { index: 0, label: 'No, exit', note: null, title: "Don't trust, stop Claude", effect: 'This session ends.' }
  ]
});
const permission = (id: string): ProjectPrompt => ({
  id, question: 'Do you want to proceed?', detail: ['rm -r build', 'Remove the build folder'],
  choices: ['Yes', "Yes, and don't ask again", 'No'].map((label, index) => ({ index, label, note: null, title: null, effect: null }))
});

let mounted: Record<string, unknown> | null = null;
beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => { if (mounted) unmount(mounted); mounted = null; document.body.innerHTML = ''; vi.useRealTimers(); });

async function render(prompt: ProjectPrompt | null, onAnswer: (id: string, c: PromptChoice) => Promise<PromptAnswerResult>) {
  const host = document.body.appendChild(document.createElement('div'));
  const props = $state({ prompt, agent: 'claude', onAnswer, mayNot: null as string | null });
  mounted = mount(PromptChoices as never, { target: host, props });
  await tick();
  return {
    props,
    buttons: () => [...host.querySelectorAll<HTMLButtonElement>('[data-testid="prompt-choice"]')],
    result: () => host.querySelector('[data-testid="prompt-result"]')!.textContent!.trim(),
    text: () => host.textContent!
  };
}
const settle = async () => { await vi.advanceTimersByTimeAsync(PROMPT_SETTLE_MS); await tick(); };

describe('PromptChoices', () => {
  it('draws every choice alike, with the path, what each does and the program’s own words; selects and focuses none', async () => {
    const onAnswer = vi.fn();
    const v = await render(trust(), onAnswer);
    await settle();
    expect(v.text()).toContain('/w/app');
    expect(v.buttons().map((b) => b.querySelector('.title')!.textContent)).toEqual(['Trust folder', "Don't trust, stop Claude"]);
    expect(v.buttons()[0].textContent).toContain('Claude can change files.');
    expect(v.buttons()[1].textContent).toContain('“No, exit”');
    expect(new Set(v.buttons().map((b) => b.className)).size).toBe(1);
    expect(v.buttons().some((b) => b.hasAttribute('aria-pressed') || b.autofocus || b === document.activeElement)).toBe(false);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    expect(onAnswer).not.toHaveBeenCalled();
  });

  it('sends only the pressed choice, once, however often it is pressed', async () => {
    let answer!: (r: PromptAnswerResult) => void;
    const onAnswer = vi.fn(() => new Promise<PromptAnswerResult>((r) => { answer = r; }));
    const v = await render(trust(), onAnswer);
    await settle();
    v.buttons()[1].click();
    await tick();
    v.buttons()[0].click();
    v.buttons()[1].click();
    expect(onAnswer).toHaveBeenCalledExactlyOnceWith('q1', expect.objectContaining({ index: 0, label: 'No, exit' }));
    expect(v.result()).toBe('Checking the terminal…');
    answer({ sent: true, message: 'Sent.' });
    await settle();
    // The last summary still holds the answered question: it is not offered again.
    expect(v.buttons()).toHaveLength(0);
    expect(v.result()).toBe('Sent.');
  });

  it('takes no press on a question that has only just replaced another', async () => {
    const onAnswer = vi.fn(async () => ({ sent: true, message: 'Sent.' }));
    const v = await render(permission('q1'), onAnswer);
    await settle();
    v.props.prompt = permission('q2');
    await tick();
    v.buttons()[0].click();
    expect(onAnswer).not.toHaveBeenCalled();
    await settle();
    v.buttons()[0].click();
    expect(onAnswer).toHaveBeenCalledExactlyOnceWith('q2', expect.objectContaining({ label: 'Yes' }));
  });

  it('says nothing was sent beside the question that is there now', async () => {
    const v = await render(permission('q1'), async () => ({ sent: false, message: 'Nothing was sent. The question changed.' }));
    await settle();
    v.buttons()[0].click();
    await settle();
    v.props.prompt = trust('q2');
    await settle();
    expect(v.result()).toBe('Nothing was sent. The question changed.');
    expect(v.buttons()).toHaveLength(2);
  });

  it('keeps the question and its choices to read where this device may not answer, and has no buttons', async () => {
    const v = await render(trust(), async () => ({ sent: false, message: 'Nothing was sent.' }));
    await settle();
    v.buttons()[0].click();
    await settle();
    // The gate refused that press, so the sentence takes the place of the buttons.
    v.props.mayNot = 'This device may not answer.';
    await tick();
    expect(v.buttons()).toHaveLength(0);
    for (const said of ['/w/app', 'Trust folder', 'Claude can change files.', '“No, exit”', 'This device may not answer.']) expect(v.text()).toContain(said);
    expect(v.result()).toBe('Nothing was sent.');
  });

  it('does not say "Sent." of the next question, and has no buttons where there is nothing to answer', async () => {
    const v = await render(permission('q1'), async () => ({ sent: true, message: 'Sent.' }));
    await settle();
    v.buttons()[0].click();
    await settle();
    v.props.prompt = permission('q2');
    await settle();
    expect(v.result()).not.toContain('Sent.');
    expect(v.buttons()).toHaveLength(3);
    v.props.prompt = null;
    await tick();
    expect(v.buttons()).toHaveLength(0);
  });
});
