// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL row; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({ places: new Map<string, unknown>(), pending: true }));

vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: { get: () => undefined, notification: () => undefined, telemetryCell: () => undefined, nameOf: () => undefined, placeOf: (id: string) => h.places.get(id), placesPending: () => h.pending }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({ interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {} } }));

import { mount, unmount, tick } from 'svelte';
import NodeRow from './NodeRow.svelte';

/** An inline terminal in a shell's transcript, before the daemon has said where it works. */
const node = {
  kind: 'terminal', pty: true, key: 'terminal:t1', desktopId: 'd1', hostKey: 'local', hostLabel: null, title: 'pwsh', detail: null,
  status: 'quiet', facts: {}, project: { repoPath: null }, activityId: 't1',
  activate: { to: 'process', desktopId: 'd1', processId: 'p1' }
};
const bare = { lead: 'pwsh', leadIsProject: false, about: null, branch: null };

let host: HTMLElement;
let mounted: Record<string, unknown>;

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

async function render(over: Record<string, unknown> = {}) {
  const props = $state<Record<string, unknown>>({
    node: { ...node }, now: Date.now(), tabStop: true, posinset: 1, setsize: 1, onActivate: () => {}, line: bare, ...over
  });
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(NodeRow, { target: host, props } as never) as Record<string, unknown>;
  await settle();
  return props;
}

const row = () => host.querySelector<HTMLElement>('.node')!;
const second = () => row().querySelectorAll('.d2');

beforeEach(() => { h.places.clear(); h.pending = true; });
afterEach(() => {
  vi.useRealTimers();
  unmount(mounted);
  host.remove();
});

describe('a row that will lead with its project keeps one height while the project is looked up', () => {
  it('its own name moves to the line that was kept for it', async () => {
    const props = await render();
    expect(row().classList.contains('two')).toBe(true);
    expect(second()).toHaveLength(1);
    expect(second()[0].querySelector('[data-testid="meta-skeleton"]')).not.toBeNull();

    h.places.set('t1', { project: { key: 'k', name: 'acme-web', branch: 'main' }, folder: null });
    props.line = { lead: 'acme-web', leadIsProject: true, about: 'pwsh', branch: 'main' };
    props.node = { ...node };
    await settle();
    expect(row().classList.contains('two')).toBe(true);
    expect(second()).toHaveLength(1);
    expect(second()[0].textContent).toBe('pwsh');
    expect(row().querySelector('[data-testid="meta-skeleton"]')).toBeNull();
  });

  it('a shell in the home folder, which is no project, says so on that line instead of losing it', async () => {
    const props = await render();
    h.places.set('t1', { project: { key: 'k', name: 'me', branch: null }, folder: null });
    props.node = { ...node };
    await settle();
    expect(row().classList.contains('two')).toBe(true);
    expect(second()).toHaveLength(1);
    expect(second()[0].textContent).toBe('~');
  });

  it('gives the line back when no place comes', async () => {
    vi.useFakeTimers();
    await render();
    expect(second()).toHaveLength(1);
    vi.advanceTimersByTime(5000);
    await settle();
    expect(second()).toHaveLength(0);
    expect(row().classList.contains('two')).toBe(false);
  });

  it('keeps nothing for a terminal started later, nor in a list too short for second lines', async () => {
    h.pending = false;
    const props = await render();
    expect(second()).toHaveLength(0);
    h.pending = true;
    props.oneLine = true;
    props.node = { ...node };
    await settle();
    expect(second()).toHaveLength(0);
  });
});
