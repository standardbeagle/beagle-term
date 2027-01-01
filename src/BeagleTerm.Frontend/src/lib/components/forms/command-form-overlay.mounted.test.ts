// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { tryRequest, runOnProducer, prompt } = vi.hoisted(() => ({
  tryRequest: vi.fn(), runOnProducer: vi.fn(), prompt: { inputBuffer: '' },
}));
vi.mock('$lib/stores/rpc', () => ({ tryRequest }));
vi.mock('../object-grid/grid-client', () => ({ runOnProducer, prefillInput: vi.fn() }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: {
    get inputBuffer() { return prompt.inputBuffer; },
    setInput(value: string) { prompt.inputBuffer = value; },
    addCommandError: vi.fn(),
    addSystemError: vi.fn(),
  },
}));

import { mount, unmount } from 'svelte';
import { commandForm } from '$lib/stores/command-form.svelte';
import CommandFormOverlay from './CommandFormOverlay.svelte';

const form = {
  name: 'cdsp', commandType: 'Function', module: null, synopsis: null, description: null, hasCommonParameters: false,
  hasDynamicParameters: false, noParameters: true, arguments: 'none', examples: [], parameterSets: [],
};

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

/** Opens the form from the line in the prompt and presses Run. */
async function runFromPrompt(line: string, ran: boolean) {
  prompt.inputBuffer = line;
  runOnProducer.mockResolvedValue(ran);
  tryRequest.mockImplementation(async (type: string) =>
    type === 'sm:form-read' ? { ok: true, value: { form, values: {}, fromSelection: false } }
      : { ok: true, value: { commandLine: 'cdsp', missing: [], problems: [], usesSelection: false, ready: true } });
  host = document.body.appendChild(document.createElement('div'));
  mounted = mount(CommandFormOverlay, { target: host });
  commandForm.open({ line });
  const run = await vi.waitFor(() => {
    const b = host!.querySelector<HTMLButtonElement>('[data-testid="form-run"]');
    if (!b || b.disabled) throw new Error('not yet');
    return b;
  }, { timeout: 5_000, interval: 10 });
  run.click();
}

afterEach(async () => {
  commandForm.close();
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  vi.clearAllMocks();
});

describe('Run in a form opened from the prompt', () => {
  it('takes the line it was opened from out of the prompt', async () => {
    await runFromPrompt('cdsp', true);
    await vi.waitFor(() => expect(prompt.inputBuffer).toBe(''), { timeout: 5_000 });
    expect(runOnProducer).toHaveBeenCalledTimes(1);
  });

  it('keeps what was typed since', async () => {
    runOnProducer.mockImplementationOnce(async () => { prompt.inputBuffer = 'ls'; return true; });
    await runFromPrompt('cdsp', true);
    await vi.waitFor(() => expect(runOnProducer).toHaveBeenCalled(), { timeout: 5_000 });
    await new Promise((r) => setTimeout(r));
    expect(prompt.inputBuffer).toBe('ls');
  });

  it('keeps the line when the command could not run', async () => {
    await runFromPrompt('cdsp', false);
    await vi.waitFor(() => expect(runOnProducer).toHaveBeenCalled(), { timeout: 5_000 });
    await new Promise((r) => setTimeout(r));
    expect(prompt.inputBuffer).toBe('cdsp');
  });
});
