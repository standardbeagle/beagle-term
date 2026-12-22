// @vitest-environment happy-dom
/**
 * Settings → Appearance → Tile titles: two templates (a terminal's header, a console pane's), each with a live preview
 * on a sample terminal, and a reset to its default.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';

vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('$lib/stores/messages', () => ({
  on: () => () => {},
  send: () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {},
  getConnectionStatus: () => 'connected',
}));

import { mount, unmount, tick } from 'svelte';
import TileTitleSettings from './TileTitleSettings.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  settingsStore.setTileTitle('terminal', '');
  settingsStore.setTileTitle('shell', '');
});

async function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(TileTitleSettings, { target: host }) as Record<string, unknown>;
  await tick();
}
const q = <T extends HTMLElement = HTMLElement>(sel: string) => host!.querySelector<T>(sel);
const previewText = (kind: string) =>
  q(`[data-testid="tile-title-preview-${kind}"] [data-testid="tile-title"]`)?.textContent?.replace(/\s+/g, ' ').trim();

describe('tile title settings', () => {
  it('shows each default and previews it on the sample terminal', async () => {
    await render();
    expect(q<HTMLInputElement>('[data-testid="tile-title-terminal"]')?.value).toBe('{project} {title} {agent} {branch} {host}');
    expect(q<HTMLInputElement>('[data-testid="tile-title-shell"]')?.value).toBe('{name} {host}');
    expect(previewText('terminal')).toBe('beagle-term Deploy panel fix Claude Code ⎇ fix/inbox-reconnect devbox');
    expect(previewText('shell')).toBe('pwsh devbox');
    // The project is the primary piece of the terminal's preview.
    expect(q('[data-testid="tile-title-preview-terminal"] [data-primary]')?.dataset.piece).toBe('project');
  });

  it('typing a template updates the setting and the preview; reset brings the default back', async () => {
    await render();
    const input = q<HTMLInputElement>('[data-testid="tile-title-terminal"]')!;
    input.value = '{name} — {cwd}';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    expect(settingsStore.tileTitleTerminal).toBe('{name} — {cwd}');
    expect(previewText('terminal')).toBe('Deploy panel fix — ~/work/core/beagle-term/src');
    const reset = [...host!.querySelectorAll<HTMLButtonElement>('button.reset')][0];
    expect(reset).toBeTruthy();
    reset.click();
    await tick();
    expect(settingsStore.tileTitleTerminal).toBe('{project} {title} {agent} {branch} {host}');
    expect(previewText('terminal')).toBe('beagle-term Deploy panel fix Claude Code ⎇ fix/inbox-reconnect devbox');
  });
});
