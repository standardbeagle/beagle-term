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
import ChatPlaceChip from './ChatPlaceChip.svelte';
import type { ChatPlace } from '$lib/utils/chat-place';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

const place = (over: Partial<ChatPlace> = {}): ChatPlace => ({
  cwd: '/w/shop-feature/src', root: '/w/shop-feature', project: 'shop', branch: 'feature',
  isLinkedWorktree: true, detached: false, git: { dirty: 3, untracked: 1, ahead: 2, behind: null }, ...over
});

async function chip(props: Record<string, unknown>): Promise<HTMLElement> {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ChatPlaceChip, { target: host, props } as never) as Record<string, unknown>;
  await tick();
  return host.querySelector<HTMLElement>('[data-testid="chat-place"]')!;
}

const text = (el: Element | null) => el?.textContent?.replace(/\s+/g, ' ').trim() ?? null;

describe('the chat place chip (§6.3)', () => {
  it('shows project · branch, the worktree badge and the git marks', async () => {
    const el = await chip({ place: place() });
    expect(text(el.querySelector('[data-testid="chat-place-name"]'))).toBe('shop');
    expect(text(el.querySelector('[data-testid="chat-place-branch"]'))).toBe('feature');
    expect(el.querySelector('[data-testid="chat-place-worktree"]')).not.toBeNull();
    expect(el.querySelector('[data-testid="chat-place-detached"]')).toBeNull();
    expect([...el.querySelectorAll('[data-testid="chat-place-git"] .git-mark')].map((m) => text(m))).toEqual(['●3', '+1', '↑2']);
  });

  it('shows an unknown git state as "–"', async () => {
    const el = await chip({ place: place({ git: null }) });
    expect(text(el.querySelector('[data-testid="chat-place-git"]'))).toBe('–');
  });

  it('outside a repository shows the folder and no git state', async () => {
    const el = await chip({ place: { cwd: '/home/me/notes', folder: '~/notes', isLinkedWorktree: false, detached: false, git: null } });
    expect(text(el.querySelector('[data-testid="chat-place-name"]'))).toBe('~/notes');
    expect(el.querySelector('[data-testid="chat-place-git"]')).toBeNull();
    expect(el.querySelector('[data-testid="chat-place-branch"]')).toBeNull();
  });

  it('opens a menu whose items act on the daemon\'s directories', async () => {
    const onTerminalHere = vi.fn();
    const onGitPanel = vi.fn();
    const onOpenFolder = vi.fn();
    const onRefresh = vi.fn();
    const el = await chip({ place: place(), onTerminalHere, onGitPanel, onOpenFolder, onRefresh });

    expect(el.querySelector('[data-testid="chat-place-menu"]')).toBeNull();
    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-button"]')!.click();
    await tick();
    expect(el.querySelector('[data-testid="chat-place-menu"]')).not.toBeNull();

    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-terminal"]')!.click();
    await tick();
    expect(onTerminalHere).toHaveBeenCalledWith('/w/shop-feature/src');
    // Choosing closes the menu.
    expect(el.querySelector('[data-testid="chat-place-menu"]')).toBeNull();

    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-button"]')!.click();
    await tick();
    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-git-panel"]')!.click();
    expect(onGitPanel).toHaveBeenCalledWith('/w/shop-feature');

    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-button"]')!.click();
    await tick();
    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-open-folder"]')!.click();
    expect(onOpenFolder).toHaveBeenCalledWith('/w/shop-feature/src');

    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-button"]')!.click();
    await tick();
    el.querySelector<HTMLButtonElement>('[data-testid="chat-place-refresh"]')!.click();
    expect(onRefresh).toHaveBeenCalledOnce();
  });

  it('offers no git panel outside a repository, and compact has no menu', async () => {
    const outside = await chip({
      place: { cwd: '/work/x', folder: 'tmp/x', isLinkedWorktree: false, detached: false, git: null },
      onGitPanel: vi.fn(), onOpenFolder: vi.fn()
    });
    outside.querySelector<HTMLButtonElement>('[data-testid="chat-place-button"]')!.click();
    await tick();
    expect(outside.querySelector('[data-testid="chat-place-git-panel"]')).toBeNull();
    expect(outside.querySelector('[data-testid="chat-place-open-folder"]')).not.toBeNull();
    unmount(mounted!);
    mounted = null;
    host?.remove();

    const compact = await chip({ place: place(), compact: true, onRefresh: vi.fn() });
    expect(compact.querySelector('[data-testid="chat-place-button"]')).toBeNull();
    expect(text(compact.querySelector('[data-testid="chat-place-branch"]'))).toBe('feature');
  });
});
