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
  fake: { items: [] as { key: string; title: string }[], show: vi.fn() }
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

  it('says how many and the oldest, and opens the queue', () => {
    fake.items = [{ key: 'a', title: 'Which database?' }, { key: 'b', title: 'Allow Bash?' }, { key: 'c', title: 'Password for host-b' }];
    render();
    const pill = host!.querySelector<HTMLButtonElement>('[data-testid="questions-pill"]')!;
    expect(pill.textContent).toContain('3 questions');
    expect(pill.getAttribute('aria-label')).toContain('Which database?; Allow Bash?; Password for host-b');
    expect(host!.querySelector('.first')?.textContent).toBe('Which database?');

    pill.click();
    expect(fake.show).toHaveBeenCalledOnce();
  });
});
