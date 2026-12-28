// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import MicButton from './MicButton.svelte';

let mounted: Record<string, unknown> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

describe('dictating into a box', () => {
  it('adds the words as they come, and never brings back a line that was sent meanwhile', async () => {
    let rec!: { onresult: (e: unknown) => void; onend: () => void };
    let stopped = false;
    class Recognizer {
      onresult = () => {};
      onend = () => {};
      constructor() { rec = this as never; }
      start() {}
      stop() { stopped = true; }
    }
    const hear = (transcript: string) => rec.onresult({ resultIndex: 0, results: [Object.assign([{ transcript }], { isFinal: false })] });
    let text = '';
    const host = document.createElement('div');
    document.body.appendChild(host);
    mounted = mount(MicButton as never, { target: host, props: {
      get value() { return text; }, onvalue: (v: string) => (text = v), recognizer: Recognizer
    } }) as Record<string, unknown>;
    host.querySelector('button')!.click();
    await tick();
    hear('run the');
    hear('run the tests');
    expect(text).toBe('run the tests');
    text = ''; // sent
    hear('run the tests now');
    expect(text).toBe('');
    expect(stopped).toBe(true);
  });
});
