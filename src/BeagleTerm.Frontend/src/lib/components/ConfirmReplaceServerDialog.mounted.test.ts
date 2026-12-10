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
vi.mock('$lib/stores/messages', () => ({ send: vi.fn(), on: vi.fn(() => () => {}), discardQueued: vi.fn(), onConnectionChange: vi.fn(() => () => {}) }));

import { mount, unmount, tick } from 'svelte';
import ConfirmReplaceServerDialog from './ConfirmReplaceServerDialog.svelte';
import type { ServerReplacePrompt } from '$lib/stores/server-replace-prompt.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

const upgrade = (over: Partial<ServerReplacePrompt> = {}): ServerReplacePrompt => ({
  requestId: 'r1', connectionKey: 'me@devbox:22', localVersion: '1.1.0', remoteVersion: '1.0.0', prompt: '',
  question: 'UpgradeImpact', timeoutMs: 60_000, deadline: Date.now() + 60_000,
  impact: ['2 /claude chats would restart with --resume (1 working)'], recommend: 'later', ...over
});

async function dialog(prompts: ServerReplacePrompt[], answers: string[]) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ConfirmReplaceServerDialog, {
    target: host,
    props: {
      prompts,
      onAnswer: (_id: string, c: string) => answers.push(c),
      onAnswerAll: (c: string) => answers.push(c),
      onExpire: () => {},
      onPutOff: () => {}
    }
  } as never) as Record<string, unknown>;
  await tick();
  return host;
}

describe('an upgrade that would cut something off is a question', () => {
  it('names exactly what would be cut off, offers Upgrade now and Later, and recommends Later when busy', async () => {
    const answers: string[] = [];
    const el = await dialog([upgrade()], answers);
    expect(el.querySelector('h2')?.textContent).toContain('Upgrade the session server?');
    expect([...el.querySelectorAll('[data-testid="upgrade-impact"] li')].map((l) => l.textContent))
      .toEqual(['2 /claude chats would restart with --resume (1 working)']);
    const later = el.querySelector<HTMLButtonElement>('[data-testid="upgrade-later"]')!;
    const now = el.querySelector<HTMLButtonElement>('[data-testid="upgrade-now"]')!;
    expect(now.textContent?.trim()).toBe('Upgrade now');
    // The recommended answer carries the primary look.
    expect(later.classList).toContain('replace-btn');
    later.click();
    now.click();
    expect(answers).toEqual(['no', 'yes']);
  });

  it('recommends Upgrade now when nothing that would be cut off is busy', async () => {
    const el = await dialog([upgrade({ recommend: 'now', impact: ['1 terminal would restart'] })], []);
    expect(el.querySelector('[data-testid="upgrade-now"]')!.classList).toContain('replace-btn');
  });

  it('a host that could not be upgraded live says why, and its Upgrade now is a restart', async () => {
    const el = await dialog([upgrade({ detail: 'the session server could not be upgraded live, so it was kept running' })], []);
    expect(el.textContent).toContain('It was not upgraded live');
    expect(el.querySelector('[data-testid="upgrade-now"]')?.textContent?.trim()).toBe('Restart now');
  });
});
