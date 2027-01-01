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

import { mount, unmount } from 'svelte';
import OutputBlock from './OutputBlock.svelte';
import type { OutputBlock as Block } from '$lib/types';

let mounted: Record<string, unknown> | null = null;
afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
  document.body.replaceChildren();
});

const text = (block: Partial<Block>): string => {
  mounted = mount(OutputBlock, { target: document.body, props: { block: { stream: 'warning', timestamp: '', ...block } as Block } });
  return document.querySelector('.output-block pre')!.textContent!;
};

describe('a line of output', () => {
  it('without text is an empty line: an older daemon and its transcripts have such lines, and one took the desktop down', () => {
    expect(text({})).toBe('');
  });

  it('shows its text without the colour codes', () => {
    expect(text({ content: '\x1b[33mcareful\x1b[0m now' })).toBe('careful now');
  });
});
