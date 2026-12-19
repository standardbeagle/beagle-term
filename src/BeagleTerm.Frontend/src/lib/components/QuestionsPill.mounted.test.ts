// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

/** The questions pill over a stand-in store: hidden at zero, the count and the oldest question, opens the queue. */

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const { fake } = vi.hoisted(() => ({
  fake: { items: [] as { key: string; title: string; asker?: string | null; where?: string | null; since?: number }[], show: vi.fn() }
}));
vi.mock('$lib/stores/questions.svelte', () => ({
  questionsStore: () => ({
    get items() { return fake.items; },
    get count() { return fake.items.length; },
    show: fake.show
  })
}));

import { mount, unmount, flushSync } from 'svelte';
import QuestionsPill from './QuestionsPill.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(QuestionsPill, { target: host });
  flushSync();
}

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
  fake.items = [];
  fake.show.mockReset();
});

describe('QuestionsPill', () => {
  it('is not there while nothing asks', () => {
    render();
    expect(host!.querySelector('[data-testid="questions-pill"]')).toBeNull();
  });

  // The one needs-you count (core-state UI Decision 6): the words moved from the old pill into its tooltip.
  it('says how many need you, lists each question in its tooltip, and opens the queue', () => {
    fake.items = [
      { key: 'a', title: 'Which database?', where: 'Desktop 1', asker: 'plan', since: Date.now() },
      { key: 'b', title: 'Allow Bash?', where: null, asker: null, since: Date.now() },
      { key: 'c', title: 'Password for host-b', where: null, asker: null, since: Date.now() }
    ];
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    expect(pill.textContent).toContain('3 need you');
    expect(pill.getAttribute('title')).toContain('Desktop 1 › plan: Which database? · now');
    expect(pill.getAttribute('title')).toContain('Password for host-b');
    expect(host!.querySelector('[role="status"]')?.textContent).toContain('Password for host-b needs you');

    pill.click();
    expect(fake.show).toHaveBeenCalledOnce();
  });
});
