// @vitest-environment jsdom
// jsdom, not happy-dom: happy-dom keeps only the last top-level node of a multi-node {@html}.
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import RichBody from './RichBody.svelte';
import { markdownRenderer } from '$lib/utils/markdown-renderer.svelte';

const COMMAND = 'claude --resume 0f0e-é';
const writeText = vi.fn<(text: string) => Promise<void>>();

let host: HTMLElement;
let mounted: Record<string, unknown>;

async function copyButton(): Promise<HTMLButtonElement> {
  await markdownRenderer.ensure();
  mounted = mount(RichBody, { target: host, props: { markdown: `Resume it:\n\n\`\`\`\n${COMMAND}\n\`\`\`\n` } });
  await tick();
  return host.querySelector<HTMLButtonElement>('[data-action="copy"]')!;
}

beforeEach(() => {
  writeText.mockReset();
  Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } });
  host = document.createElement('div');
  document.body.appendChild(host);
});

afterEach(() => {
  unmount(mounted);
  host.remove();
  vi.useRealTimers();
});

describe('RichBody: the Copy button of a code block', () => {
  it('puts the code on the clipboard and says so for a moment', async () => {
    writeText.mockResolvedValue();
    const button = await copyButton();
    vi.useFakeTimers();
    button.click();
    await vi.advanceTimersByTimeAsync(0);
    expect(writeText).toHaveBeenCalledExactlyOnceWith(COMMAND);
    expect(button.textContent).toBe('Copied');
    await vi.advanceTimersByTimeAsync(2000);
    expect(button.textContent).toBe('Copy');
  });

  it('says the copy failed when the clipboard refuses it', async () => {
    writeText.mockRejectedValue(new Error('not allowed'));
    const button = await copyButton();
    button.click();
    await vi.waitFor(() => expect(button.textContent).toBe('Copy failed'));
  });
});
