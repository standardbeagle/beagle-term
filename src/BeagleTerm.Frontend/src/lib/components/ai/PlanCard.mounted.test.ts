// @vitest-environment jsdom
/**
 * A plan as the formatted text it is. The markdown goes through DOMPurify, which needs a real parser.
 */
import { afterEach, describe, expect, it, vi } from 'vitest';
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { flushSync, mount, unmount } from 'svelte';
import PlanCard from './PlanCard.svelte';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) void unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

function render(props: { plan: string; before?: string }) {
  mounted = mount(PlanCard, { target: document.body, props });
  flushSync();
}

describe('PlanCard', () => {
  it('shows all of a plan as formatted text, with nothing of the agent run or hidden', async () => {
    render({ plan: '# Goal\n\n- first\n- sec\u202eond\n\n<img src=x onerror=alert(1)>' });
    await vi.waitFor(() => { flushSync(); expect(document.querySelectorAll('li')).toHaveLength(2); });
    expect(document.querySelector('h1')!.textContent).toBe('Goal');
    expect(document.querySelectorAll('li')[1].textContent).toBe('sec⟨U+202E⟩ond');
    expect(document.querySelector('img')).toBeNull();
    expect(document.querySelector('[data-testid="plan-change"]')).toBeNull();
  });

  it.each([
    ['shell variables', '- run `x`\n- export PATH=$HOME/bin:$PATH', 'export PATH=$HOME/bin:$PATH'],
    ['a formula that draws nothing', '- $\\phantom{drop the database}$', 'drop the database'],
    ['where a link goes', '- see [the docs](https://example.org/x "t")', '[the docs](https://example.org/x "t")'],
    ['a definition nobody uses', '- one\n\n[x]: # "drop it"', '[x]: # "drop it"'],
    ['a character written as its number', '- a&#x202e;b', 'a&#x202e;b']
  ])('leaves out nothing: %s', async (_what, plan, text) => {
    render({ plan });
    await vi.waitFor(() => { flushSync(); expect(document.querySelector('li')).not.toBeNull(); });
    expect(document.querySelector('.text')!.textContent).toContain(text);
  });

  it('shows a plan as it was written when its formatted form would lose some of it', async () => {
    const plan = '| a |\n|---|\n| one | dropped cell |';
    render({ plan: '- first' });
    await vi.waitFor(() => { flushSync(); expect(document.querySelector('li')).not.toBeNull(); });
    void unmount(mounted!);
    render({ plan });
    expect(document.querySelector('[data-testid="plan-as-written"]')!.textContent).toBe(plan);
  });

  it('says when there is no text, and when a new version is the old one', () => {
    render({ plan: '', before: '' });
    expect(document.querySelector('[data-testid="plan-missing"]')).not.toBeNull();
    expect(document.body.textContent).toContain('The same as the last version.');
  });
});
