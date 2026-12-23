// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL block; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});
vi.mock('svelte/reactivity', async () => {
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte/reactivity')>(resolve(dirname(packagePath), 'src/reactivity/index-client.js'));
});

// What the card says is HelpCard's own business (it asks the daemon); here only whether the block shows it.
const card = vi.hoisted(() => ({ close: undefined as undefined | (() => void) }));
vi.mock('./assist/HelpCard.svelte', () => ({
  default: (_anchor: unknown, props: { onClose: () => void }) => { card.close = props.onClose; }
}));
vi.mock('./InlinePtyTerminal.svelte', () => ({ default: () => {} }));
vi.mock('./PaneInterruptionMarker.svelte', () => ({ default: () => {} }));
vi.mock('./ObjectTable.svelte', () => ({ default: () => {} }));
vi.mock('./OutputBlock.svelte', () => ({ default: () => {} }));
vi.mock('./SlotStartAgain.svelte', () => ({ default: () => {} }));
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: { getSessionManager: () => undefined, get sessionManagers() { return new Map(); } }
}));
import { mount, unmount, flushSync } from 'svelte';
import ExecutionBlock from './ExecutionBlock.svelte';

/**
 * The help card on a block's command: it comes up for a pointer that rests on the
 * command, also one that arrived while the command was still running. The browser sends no second mouseenter
 * when the block finishes, so a card decided only at mouseenter never came for that pointer.
 */

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

function render(running: boolean) {
  host = document.createElement('div');
  document.body.appendChild(host);
  const props = $state({
    execution: {
      id: 'e1', command: 'Get-Date', sessionId: 'sm-1', sessionManagerId: 'sm-1', startTime: new Date(),
      outputs: [] as unknown[], ...(running ? {} : { endTime: new Date() })
    } as Record<string, unknown>,
    isFullscreen: false
  });
  mounted = mount(ExecutionBlock, { target: host, props } as never) as Record<string, unknown>;
  flushSync();
  return props;
}

const command = () => host!.querySelector('.command') as HTMLElement;
const cardShown = () => command().classList.contains('has-card');
function hover(on: boolean) {
  hoverHeader(on);
  command().dispatchEvent(new MouseEvent(on ? 'mouseenter' : 'mouseleave'));
  flushSync();
}
function hoverHeader(on: boolean) {
  host!.querySelector('.command-header')!.dispatchEvent(new MouseEvent(on ? 'mouseenter' : 'mouseleave'));
  flushSync();
}
function wait(ms: number) {
  vi.advanceTimersByTime(ms);
  flushSync();
}

beforeEach(() => { vi.useFakeTimers(); });
afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  host = null;
  mounted = null;
  vi.useRealTimers();
});

describe('help card on the command', () => {
  it('comes up after a short rest on a finished block', () => {
    render(false);
    hover(true);
    wait(500);
    expect(cardShown()).toBe(false);
    wait(150);
    expect(cardShown()).toBe(true);
  });

  it('comes up for a pointer that arrived while the command ran, once the block finishes', () => {
    const props = render(true);
    hover(true);
    wait(1000);
    expect(cardShown()).toBe(false);
    props.execution = { ...props.execution, endTime: new Date() };
    flushSync();
    wait(650);
    expect(cardShown()).toBe(true);
  });

  it('does not come up for a pointer that left before the block finished', () => {
    const props = render(true);
    hover(true);
    hover(false);
    props.execution = { ...props.execution, endTime: new Date() };
    flushSync();
    wait(1000);
    expect(cardShown()).toBe(false);
  });

  it('stays closed when the user closes it with the pointer still there, until the pointer comes back', () => {
    render(false);
    hover(true);
    wait(650);
    expect(cardShown()).toBe(true);
    card.close!();
    flushSync();
    wait(1000);
    expect(cardShown()).toBe(false);
    hover(false);
    hover(true);
    wait(650);
    expect(cardShown()).toBe(true);
  });

  it('stays while the pointer is elsewhere on the header, on its way to the card', () => {
    render(false);
    hover(true);
    wait(650);
    command().dispatchEvent(new MouseEvent('mouseleave'));
    wait(1000);
    expect(cardShown()).toBe(true);
    hoverHeader(false);
    wait(450);
    expect(cardShown()).toBe(false);
  });

  it('goes a moment after the pointer leaves', () => {
    render(false);
    hover(true);
    wait(650);
    hover(false);
    wait(100);
    expect(cardShown()).toBe(true);
    wait(350);
    expect(cardShown()).toBe(false);
  });
});
