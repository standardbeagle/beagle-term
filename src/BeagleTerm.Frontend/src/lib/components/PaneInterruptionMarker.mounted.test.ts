// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  restart: vi.fn(),
  dismissLostSession: vi.fn()
}));

vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: {
    reasonFor: () => 'daemon-restarted',
    entryFor: () => ({ sessionManagerId: 'sm-1', restart: h.restart })
  },
  describeLostSession: () => 'The session server restarted; this terminal ended.'
}));
vi.mock('$lib/stores/process.svelte', () => ({ processStore: { attachProcess: vi.fn() } }));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { dismissLostSession: (...a: unknown[]) => h.dismissLostSession(...a) }
}));

import { mount, unmount, tick } from 'svelte';
import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

beforeEach(async () => {
  h.restart.mockReset();
  h.dismissLostSession.mockReset();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PaneInterruptionMarker, { target: host, props: { sessionId: 'p-1' } } as never) as Record<string, unknown>;
  await tick();
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function clickRestart() {
  (host!.querySelector('[data-testid="restart-interruption"]') as HTMLButtonElement).click();
  // The restart may be async (an alias expanded first): let it settle, then render.
  await Promise.resolve();
  await Promise.resolve();
  await tick();
}

describe('PaneInterruptionMarker Restart', () => {
  it('dismisses the tombstone once the restart says it started', async () => {
    h.restart.mockResolvedValue({ ok: true });
    await clickRestart();
    expect(h.restart).toHaveBeenCalledWith('p-1');
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
  });

  // A refused restart used to dismiss the tombstone anyway, with the reason posted to whichever
  // tab was in front — so clicking Restart made the pane go quiet and nothing ran.
  it('keeps the marker and shows why when the restart was refused', async () => {
    h.restart.mockReturnValue({ ok: false, message: 'Not restarted: no directory.' });
    await clickRestart();
    expect(h.dismissLostSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toBe('Not restarted: no directory.');
    expect(host!.querySelector('[data-testid="restart-interruption"]')).not.toBeNull();
  });

  it('keeps the marker when the restart throws', async () => {
    h.restart.mockRejectedValue(new Error('bridge down'));
    await clickRestart();
    expect(h.dismissLostSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toContain('bridge down');
  });
});
