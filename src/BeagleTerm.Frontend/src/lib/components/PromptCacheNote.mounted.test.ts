// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the real component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, flushSync } from 'svelte';
import PromptCacheNote from './PromptCacheNote.svelte';
import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';

const record: PromptCacheRecord = { agentId: 'p1', working: false, state: 'lapsed', repliedAt: 0, warmUntil: 1, contextTokens: 180_000 };
let mounted: Record<string, unknown> | null = null;

function render(props: { record: PromptCacheRecord | undefined; onCompact?: () => void }): HTMLElement {
  const host = document.createElement('div');
  mounted = mount(PromptCacheNote, { target: host, props: { now: 3 * 3_600_000, ...props } });
  flushSync();
  return host;
}

afterEach(async () => {
  if (mounted) await unmount(mounted);
  mounted = null;
});

describe('PromptCacheNote', () => {
  it('draws nothing without a record', () => expect(render({ record: undefined }).textContent?.trim()).toBe(''));

  it('is one line, with no act of its own where there is no cheaper way', () => {
    const host = render({ record });
    expect(host.querySelector('[data-testid="prompt-cache-note"]')?.textContent).toContain('Paused 3 h. Answering re-reads about 180k tokens.');
    expect(host.querySelector('button')).toBeNull();
  });

  it('offers to compact where the agent can', () => {
    const onCompact = vi.fn();
    render({ record, onCompact }).querySelector<HTMLButtonElement>('[data-testid="prompt-cache-compact"]')!.click();
    expect(onCompact).toHaveBeenCalledOnce();
  });
});
