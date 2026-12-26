// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL card; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  activity: new Map<string, Record<string, unknown>>(),
  notices: new Map<string, { seq: number; title: string; body: string }>(),
  preview: new Map<string, { lines: string[]; screen?: { cols: number; rows: number; lines: string[] } }>(),
  watch: vi.fn(),
  release: vi.fn(),
  request: vi.fn(),
  clear: vi.fn()
}));

vi.mock('$lib/stores/process-activity.svelte', () => ({
  processActivity: {
    statusCell: () => undefined,
    get: (id: string) => h.activity.get(id),
    notification: (id: string) => h.notices.get(id),
    nameOf: () => undefined,
    placeOf: () => undefined
  }
}));
vi.mock('$lib/stores/process-preview.svelte', () => ({
  processPreview: {
    get: (id: string) => h.preview.get(id),
    watch: (...a: unknown[]) => {
      h.watch(...a);
      return h.release;
    }
  }
}));
vi.mock('$lib/stores/attention.svelte', () => ({
  attentionStore: { request: (...a: unknown[]) => h.request(...a), clear: (...a: unknown[]) => h.clear(...a) }
}));
vi.mock('$lib/stores/interruptions.svelte', () => ({ interruptions: { forOwner: () => undefined, setLostSessionSettler: () => {} } }));


import { mount, unmount, tick } from 'svelte';
import DockIcon from './DockIcon.svelte';

// "When hovering over compact column entries the two hover effects overlap": the icon carried a
// native `title` (and its badges and ⋯ theirs) under the hover card. One hover surface, placed clear.

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;
const proc = { id: 'p1', name: 'claude', type: 'pty', state: 'running', daemonProcessId: 'd1', command: 'claude' };

async function settle() {
  for (let i = 0; i < 4; i++) {
    await tick();
    await Promise.resolve();
  }
}

function render() {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(DockIcon, {
    target: host,
    props: { process: proc, isForeground: false, executing: false, onUndock: () => {}, menuItems: () => [] }
  } as never) as Record<string, unknown>;
  return host.querySelector('[data-testid="dock-card"]') as HTMLElement;
}

const hovers = () => document.querySelectorAll('[data-testid="dock-hover"]');

describe('DockIcon hover', () => {
  beforeEach(() => {
    h.activity.clear();
  });
  afterEach(() => {
    vi.useRealTimers();
    if (mounted) unmount(mounted);
    mounted = null;
    host?.remove();
    host = null;
    hovers().forEach((n) => n.remove());
    document.querySelectorAll('[role="menu"]').forEach((n) => n.remove());
  });

  it('has one hover surface: the card, and no native tooltip on the icon, its marks or its menu button', async () => {
    vi.useFakeTimers();
    h.activity.set('d1', { state: 'needs-input', agent: 'claude', evidence: 'Allow edit?' });
    const icon = render();
    await settle();
    expect(icon.querySelector('.dock-open')!.getAttribute('aria-label')).toContain('Claude Code');
    expect(icon.hasAttribute('title')).toBe(false);
    expect(icon.querySelectorAll('[title]')).toHaveLength(0);

    icon.getBoundingClientRect = () => ({ left: 500, right: 560, top: 100, bottom: 160, width: 60, height: 60, x: 500, y: 100, toJSON() {} }) as DOMRect;
    icon.dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' }));
    vi.advanceTimersByTime(500);
    await settle();
    expect(hovers()).toHaveLength(1);
    // Beside the icon, clear of the badges that stand out past its box: never over it, so never over
    // the icons stacked above and below it in the column.
    const card = hovers()[0] as HTMLElement;
    expect(card.dataset.side).toBe('left');
    expect(parseFloat(card.style.left) + parseFloat(card.style.width)).toBeLessThanOrEqual(500 - 8);
  });

  it('a touch shows no card, and a long-press opens only the menu', async () => {
    vi.useFakeTimers();
    const icon = render();
    await settle();
    icon.dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'touch' }));
    vi.advanceTimersByTime(1000);
    await settle();
    expect(hovers()).toHaveLength(0);
    icon.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 10, clientY: 10 }));
    vi.advanceTimersByTime(1000);
    await settle();
    expect(hovers()).toHaveLength(0);
  });
});
