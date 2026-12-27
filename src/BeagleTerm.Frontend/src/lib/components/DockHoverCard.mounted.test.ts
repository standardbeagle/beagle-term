// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL card; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

import { mount, unmount, tick } from 'svelte';
import DockHoverCard from './DockHoverCard.svelte';
import { agentFace, dockIdentity } from '$lib/utils/dock-identity';
import { dockHoverRows } from '$lib/utils/dock-hover';

let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
});

const NOW = Date.parse('2026-12-01T12:00:00Z');
const repo = { state: 'repo' as const, root: '/src/beta', mainRoot: '/src/beta', branch: 'fix/beta' };
const identity = dockIdentity({ type: 'pty', command: 'codex', displayName: 'codex', daemonAgent: 'codex', repo, title: 'Port the parser' });

function render(over: Record<string, unknown> = {}) {
  const host = document.createElement('div');
  document.body.appendChild(host);
  const rows = dockHoverRows({
    identity, repo, cwd: '/src/beta', host: { kind: 'ssh', label: 'buildhost3' }, state: 'working',
    stateSince: NOW - 14 * 60_000, now: NOW, lastLine: 'compiling…', desktopName: 'Desktop 1',
    reviews: [{ title: 'Plan', since: new Date(NOW - 60_000).toISOString() }]
  });
  mounted = mount(DockHoverCard, {
    target: host,
    props: { id: 'hc1', identity, activity: 'working', rows, anchor: { top: 100, left: 800, right: 1000, bottom: 140 }, ...over }
  } as never) as Record<string, unknown>;
}

describe('DockHoverCard', () => {
  it('shows who, what and every row, as a tooltip moved to the body', async () => {
    render();
    await tick();
    const tip = document.getElementById('hc1')!;
    expect(tip.parentElement).toBe(document.body);
    expect(tip.getAttribute('role')).toBe('tooltip');
    expect(tip.querySelector('[data-testid="dock-hover-lead"]')?.textContent).toBe('beta');
    expect(tip.querySelector('[data-testid="dock-hover-who"]')?.textContent).toBe('Codex');
    const value = (k: string) => tip.querySelector(`[data-row="${k}"] .value`)?.textContent;
    expect(value('agent')).toBe('Codex');
    expect(value('project')).toBe('beta · fix/beta');
    expect(value('host')).toBe('SSH · buildhost3');
    expect(value('state')).toBe('Working 14m');
    expect(value('last')).toBe('compiling…');
    expect(value('desktop')).toBe('Desktop 1');
    expect(value('reviews')).toBe('1 waiting · oldest 1m');
    expect(tip.querySelector('[data-row="reviews"] li')?.textContent).toBe('Plan');
    expect(tip.style.getPropertyValue('--agent-color')).toBe(agentFace('codex').color);
  });

  it('sits to the left of a card on the right rail, and nothing in it is focusable', async () => {
    render();
    await tick();
    const tip = document.getElementById('hc1')!;
    expect(tip.dataset.side).toBe('left');
    expect(parseFloat(tip.style.left)).toBeLessThan(800);
    expect(tip.querySelector('button, a, input, [tabindex]')).toBeNull();
  });

  it('tells its owner when the pointer is on it', async () => {
    const onEnter = vi.fn();
    const onLeave = vi.fn();
    render({ onEnter, onLeave });
    await tick();
    const tip = document.getElementById('hc1')!;
    tip.dispatchEvent(new PointerEvent('pointerenter'));
    tip.dispatchEvent(new PointerEvent('pointerleave'));
    expect(onEnter).toHaveBeenCalledOnce();
    expect(onLeave).toHaveBeenCalledOnce();
  });

describe('the why-line', () => {
  const why = { level: 'waiting', rank: 2, headline: 'Working', detail: 'waiting on 2 fleet runs queued on build-a (memory full, #4 in line)', ageStyle: 'trailing', ageFrom: Date.now() - 3 * 60_000 };

  it('leads the card, and is all the brief glance shows', async () => {
    render({ why, full: false });
    await tick();
    expect(document.querySelector('[data-testid="dock-hover-why"]')?.textContent)
      .toBe('Working · waiting on 2 fleet runs queued on build-a (memory full, #4 in line) · last activity 3m ago');
    expect(document.querySelector('[data-row]')).toBeNull();
  });

  it('stays above the rows once the whole card is due', async () => {
    render({ why, full: true });
    await tick();
    expect(document.querySelector('[data-testid="dock-hover-why"]')).not.toBeNull();
    expect(document.querySelector('[data-row="state"]')).not.toBeNull();
  });
});
});
