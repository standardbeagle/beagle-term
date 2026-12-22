// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});
// The component's own wiring reaches the whole window; these tests hand it items instead.
vi.mock('$lib/stores/status-items-wiring', () => ({ clickStatusItem: vi.fn(), wireStatusItems: () => () => {} }));
vi.mock('$lib/stores/status-items.svelte', () => ({ statusItemsStore: { items: [], manyHosts: false } }));
const toast = vi.fn();
vi.mock('$lib/stores/notifications.svelte', () => ({ notificationStore: { showToast: (...a: unknown[]) => toast(...a) } }));

import { mount, unmount, flushSync } from 'svelte';
import StatusItems from './StatusItems.svelte';
import type { HostedStatusItem } from '$lib/utils/status-items';

let mounted: ReturnType<typeof mount> | null = null;
afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  document.body.innerHTML = '';
  toast.mockReset();
});

function hosted(i: number, over: Partial<HostedStatusItem> = {}): HostedStatusItem {
  return {
    id: `p:proc:k${i}`, source: 'pushed', key: `k${i}`, label: null, text: `item ${i}`, title: null, tone: null, click: null,
    clickAction: 'focus', ownerProcessId: 'proc', running: false, uid: `d:${i}`, sessionManagerId: 'sm', hostKey: 'local',
    hostLabel: 'This PC', ...over
  };
}

function render(items: HostedStatusItem[], onItemClick = vi.fn(async () => null as string | null), manyHosts = false, width?: number) {
  const target = document.createElement('div');
  document.body.appendChild(target);
  mounted = mount(StatusItems, { target, props: { items, manyHosts, onItemClick, ...(width !== undefined ? { width } : {}) } });
  flushSync();
  return { target, onItemClick };
}

describe('StatusItems', () => {
  it('shows each item with its tone, and its whole text in the tooltip', () => {
    const { target } = render([hosted(1, { tone: 'warn', title: 'detail' }), hosted(2, { running: true })]);
    const buttons = target.querySelectorAll<HTMLButtonElement>('.status-item');
    expect(buttons).toHaveLength(2);
    expect(buttons[0].classList.contains('tone-warn')).toBe(true);
    expect(buttons[0].textContent).toContain('item 1');
    expect(buttons[0].title).toContain('detail');
    expect(buttons[1].querySelector('.run-dot')).not.toBeNull();
  });

  it('names each item\'s host when items come from more than one', () => {
    const { target } = render([hosted(1, { hostLabel: 'devbox' })], undefined, true);
    expect(target.querySelector('.status-item')!.textContent).toContain('devbox · item 1');
  });

  it('carries out a click, and says why when it could not', async () => {
    const onItemClick = vi.fn(async () => 'The terminal that set this item is not on an open desktop');
    const { target } = render([hosted(1)], onItemClick);
    target.querySelector<HTMLButtonElement>('.status-item')!.click();
    await vi.waitFor(() => expect(toast).toHaveBeenCalled());
    expect(onItemClick).toHaveBeenCalledWith(expect.objectContaining({ uid: 'd:1' }));
    expect(toast.mock.calls[0][1]).toContain('not on an open desktop');
  });

  it('puts what does not fit behind a +N menu', () => {
    // Room for one item and the +N button (happy-dom has no layout to measure).
    const { target, onItemClick } = render([hosted(1), hosted(2), hosted(3)], undefined, false, 130);
    expect(target.querySelectorAll('.status-item')).toHaveLength(1);
    const more = target.querySelector<HTMLButtonElement>('.status-more')!;
    expect(more.textContent).toBe('+2');
    more.click();
    flushSync();
    const entries = target.querySelectorAll<HTMLButtonElement>('.menu-item');
    expect([...entries].map((e) => e.textContent?.trim())).toEqual(['item 2', 'item 3']);
    entries[1].click();
    expect(onItemClick).toHaveBeenCalledWith(expect.objectContaining({ uid: 'd:3' }));
  });

  describe('rich items', () => {
    const rich = {
      icon: '✻', meter: { value: 1, max: 4 },
      segments: [
        { text: '✻ 0%', tone: 'bad' as const, title: 'alice: out in ~3h', click: 'ai-usage --open alice', icon: null, meter: { value: 100, max: 100 } },
        { text: '◎ 86%', tone: null, title: null, click: null, icon: null, meter: null }
      ],
      tooltip: [
        { heading: '✻ Claude · alice', rows: [{ label: 'week', value: '0% left · resets in 4d', tone: 'bad' as const, meter: { value: 100, max: 100 } }], note: 'out in ~3h at 12%/h' }
      ]
    };

    it('draws each segment as its own button, and a click runs the segment\'s command or does what the item does', async () => {
      const { target, onItemClick } = render([hosted(1, { rich, text: '✻ 0% ◎ 86%' })]);
      const segs = target.querySelectorAll<HTMLButtonElement>('[data-testid="status-segment"]');
      expect(segs).toHaveLength(2);
      expect(segs[0].classList.contains('tone-bad')).toBe(true);
      expect(segs[0].querySelector('[role="meter"]')?.getAttribute('aria-valuenow')).toBe('100');
      expect(target.querySelector('.status-icon')?.textContent).toBe('✻');
      segs[0].click();
      await Promise.resolve();
      expect(onItemClick).toHaveBeenLastCalledWith(expect.objectContaining({ clickAction: 'run', click: 'ai-usage --open alice' }));
      segs[1].click();
      await Promise.resolve();
      expect(onItemClick).toHaveBeenLastCalledWith(expect.objectContaining({ clickAction: 'focus' }));
    });

    it('shows the structured tooltip on focus, as text, and no native title beside it', () => {
      const { target } = render([hosted(1, { rich: { segments: [], tooltip: rich.tooltip }, title: 'plain detail' })]);
      const button = target.querySelector<HTMLButtonElement>('.status-item')!;
      expect(button.getAttribute('title')).toBeNull();
      expect(button.getAttribute('aria-label')).toContain('plain detail');
      button.dispatchEvent(new FocusEvent('focus'));
      flushSync();
      const card = document.querySelector('[data-testid="status-card"]')!;
      expect(card).not.toBeNull();
      expect(card.querySelector('h3')?.textContent).toBe('✻ Claude · alice');
      expect(card.querySelector('dt')?.textContent).toBe('week');
      expect(card.querySelector('.note')?.textContent).toBe('out in ~3h at 12%/h');
      expect(card.textContent).toContain('Click to show the terminal that set it');
      expect(button.getAttribute('aria-describedby')).toBe(card.id);
      button.dispatchEvent(new FocusEvent('blur'));
      flushSync();
      expect(document.querySelector('[data-testid="status-card"]')).toBeNull();
    });

    it('renders markup a terminal sent as text', () => {
      const evil = '<img src=x onerror=alert(1)>';
      const { target } = render([hosted(1, { rich: { segments: [], tooltip: [{ heading: evil, rows: [], note: null }] } })]);
      target.querySelector<HTMLButtonElement>('.status-item')!.dispatchEvent(new FocusEvent('focus'));
      flushSync();
      const card = document.querySelector('[data-testid="status-card"]')!;
      expect(card.querySelector('img')).toBeNull();
      expect(card.querySelector('h3')?.textContent).toBe(evil);
    });

    it('a segment with its own title shows that in the card', () => {
      const { target } = render([hosted(1, { rich })]);
      const seg = target.querySelector<HTMLButtonElement>('[data-testid="status-segment"]')!;
      seg.dispatchEvent(new FocusEvent('focus'));
      flushSync();
      const card = document.querySelector('[data-testid="status-card"]')!;
      expect(card.querySelector('[data-testid="status-card-lead"]')?.textContent).toBe('✻ 0%');
      expect(card.textContent).toContain('alice: out in ~3h');
      expect(card.textContent).toContain('Click to run in a new terminal: ai-usage --open alice');
    });

    it('shows the long text when the bar has room and the short one when it does not', () => {
      const r = { short: '0%', long: 'Claude 0% left · Codex 86% left', segments: [], tooltip: [] };
      const wide = render([hosted(1, { text: 'Claude 0% · Codex 86%', rich: r })], undefined, false, 1200);
      expect(wide.target.querySelector('.status-text')?.textContent).toBe('Claude 0% left · Codex 86% left');
      unmount(mounted!); mounted = null; document.body.innerHTML = '';
      const narrow = render([hosted(1, { text: 'Claude 0% · Codex 86%', rich: r })], undefined, false, 100);
      expect(narrow.target.querySelector('.status-text')?.textContent).toBe('0%');
    });
  });
});
