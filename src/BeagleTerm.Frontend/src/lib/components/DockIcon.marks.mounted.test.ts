// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL icon; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
// SvelteMap too: the server build is a plain Map, and nothing drawn from it would ever change.
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

import { mount, unmount, tick } from 'svelte';
import DockIcon from './DockIcon.svelte';
import DockCard from './DockCard.svelte';
import { surfaces } from '$lib/stores/surfaces.svelte';
import { surfaceWaits } from '$lib/stores/interview-popup.svelte';
import { processMessages } from '$lib/stores/process-messages.svelte';
import { messagesPopover } from '$lib/stores/messages-popover.svelte';

const proc = { id: 'p1', name: 'claude', type: 'pty', state: 'running', daemonProcessId: 'd1', command: 'claude' };
let host: HTMLElement;
let mounted: Array<Record<string, unknown>> = [];

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}
const interview = (status: string, over: Record<string, unknown> = {}) => ({
  id: 'iv-1', ownerProcessId: 'd1', kind: 'frame', placement: 'panel', actions: [], state: 'fresh', seq: 1,
  data: { app: 'beagle-interview/1', html: '<p/>', title: 'Plan', status, round: 1, questions: [{ id: 'name', title: 'Name?', kind: 'text' }] },
  ...over
});

describe('a docked terminal’s marks', () => {
  const onUndock = vi.fn();
  beforeEach(() => {
    surfaces.reset();
    processMessages.reset();
    messagesPopover.close();
    onUndock.mockReset();
    host = document.createElement('div');
    document.body.appendChild(host);
    const common = { process: proc, isForeground: false, executing: false, onUndock };
    mounted = [
      mount(DockIcon, { target: host, props: { ...common, menuItems: () => [] } } as never),
      mount(DockCard, { target: host, props: { ...common, collapsed: false } } as never)
    ] as Array<Record<string, unknown>>;
  });
  afterEach(() => {
    mounted.forEach((m) => unmount(m));
    host.remove();
  });
  const icon = () => host.querySelector<HTMLElement>('[data-view="compact"]')!;
  const asks = () => host.querySelector<HTMLElement>('[data-testid="dock-icon-asks"]')?.dataset.count ?? null;
  const alarm = () => icon().querySelector('[data-alert]')?.getAttribute('data-alert') ?? null;
  const chip = () => host.querySelector<HTMLElement>('[data-testid="interview-chip"]');

  it('counts an interview while it asks, and not once it is answered or done: no mark, no throb, no chip', async () => {
    surfaces.changed({ sessionId: 'sm-1', surface: interview('asking') });
    await settle();
    expect(asks()).toBe('1');
    expect(alarm()).toBe('hold');
    expect(chip()?.dataset.tone).toBe('needs');

    surfaces.changed({ sessionId: 'sm-1', surface: interview('thinking', { seq: 2 }) });
    await settle();
    expect(asks()).toBeNull();
    expect(alarm()).toBeNull();

    surfaces.changed({ sessionId: 'sm-1', surface: interview('done', { seq: 3 }) });
    await settle();
    expect(asks()).toBeNull();
    expect(alarm()).toBeNull();
    expect(chip()).toBeNull();
    // Still kept as the record.
    expect(surfaces.all).toHaveLength(1);
  });

  // Decision 8: the icon gains the StateOrb badge, in the shapes the header and the rail draw.
  it('wears its state as an orb badge at the lower right', () => {
    const orb = icon().querySelector<HTMLElement>('[data-testid="dock-icon-orb"]');
    expect(orb).not.toBeNull();
    expect(orb!.querySelector('svg.orb')).not.toBeNull();
    expect(orb!.dataset.orb).toBeTruthy();
  });

  it('a submitted review and a closed surface wait on nobody', () => {
    const s = (over: Record<string, unknown>) => ({ ...interview('asking'), sessionManagerId: 'sm', ...over }) as never;
    expect(surfaceWaits(s({}))).toBe(true);
    expect(surfaceWaits(s({ review: { state: 'submitted', since: '' } }))).toBe(false);
    expect(surfaceWaits(s({ state: 'closed' }))).toBe(false);
    expect(surfaceWaits(s({ kind: 'markdown', data: {}, review: { state: 'pending', since: '' } }))).toBe(true);
    expect(surfaceWaits(s({ kind: 'markdown', data: {} }))).toBe(false);
  });

  it('marks unread messages on the icon and the card alike, opens them without undocking, and drops them when read', async () => {
    processMessages.activity({ processId: 'd1', mail: { unread: 2 } });
    await settle();
    const marks = [...host.querySelectorAll<HTMLButtonElement>('[data-testid="message-mark"]')];
    expect(marks.map((m) => [m.dataset.count, m.getAttribute('aria-label')])).toEqual([['2', '2 unread messages'], ['2', '2 unread messages']]);
    expect(marks.every((m) => m.querySelector('[data-mark-icon="message"]'))).toBe(true);
    expect(icon().querySelector('.dock-open')!.getAttribute('aria-label')).toContain('2 unread messages');
    marks[0].click();
    expect(messagesPopover.target?.owners.map((o) => o.processId)).toEqual(['d1']);
    marks[1].dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    expect(onUndock).not.toHaveBeenCalled();

    processMessages.activity({ processId: 'd1', mail: { unread: 0 } });
    await settle();
    expect(host.querySelector('[data-testid="message-mark"]')).toBeNull();
  });
});
