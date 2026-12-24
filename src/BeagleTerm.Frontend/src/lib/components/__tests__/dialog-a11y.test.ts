// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// This file mounts real components; the repo's Node tests resolve Svelte's server entry
// (mount unavailable), so force the client build — the pattern file-editor.test.ts established.
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(
    resolve(dirname(packagePath), pkg.module)
  );
});

import { mount, unmount, tick } from 'svelte';

/**
 * The three modal dialogs are plain <div role="dialog"> with only an Escape handler, so Tab
 * walked out into the page behind them, and the connection picker had no accessible name.
 * These mount the REAL dialogs and drive them: axe for the automated rules, and actual Tab /
 * Shift+Tab keydowns for the trap. (The shared focusTrap's own unit tests cover the synthetic
 * edge cases in lib/utils/focus-trap.test.ts.)
 */

// The autocomplete subscribes to the bus for its list; stub the bus and keep the handlers.
const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: vi.fn((type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  }),
  // The autocomplete requests its list through rpc.ts, which needs these too.
  onConnectionChange: vi.fn(() => () => {}),
  discardQueued: vi.fn()
}));

import AuthDialog from '../AuthDialog.svelte';
import ConfirmReplaceServerDialog from '../ConfirmReplaceServerDialog.svelte';
import ConnectionAutocomplete from '../ConnectionAutocomplete.svelte';
import ReplaceServerChoiceDialog from '../ReplaceServerChoiceDialog.svelte';
import { parseReplacePreview } from '$lib/utils/server-replacement';
// Imported after the components: axe pulls its own DOM shims, and the import order here once
// resolved 'svelte' to its server build (mount unavailable) when axe came first.
import axe from 'axe-core';

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;

afterEach(() => {
  if (mounted) { void unmount(mounted); mounted = null; }
  host?.remove();
});

function mountIn(component: never, props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component, { target: host, props }) as Record<string, unknown>;
  return host;
}

/**
 * Svelte runs actions and $effect subscriptions on the DEFERRED effect queue — a tick after
 * mount — so a Tab dispatched before that meets a dialog with no trap attached. Every test
 * awaits this between mount and interaction (and between a bus emission and the re-render).
 */
async function settled(): Promise<void> {
  await tick();
}

/**
 * happy-dom has no layout engine, so offsetParent is null everywhere and the trap's
 * visibility filter would see nothing. Map the dialog subtree to visible, the way a real
 * browser reports it.
 */
function pretendVisible(root: HTMLElement): void {
  for (const el of root.querySelectorAll('*')) {
    Object.defineProperty(el, 'offsetParent', { get: () => root, configurable: true });
  }
}

function pressTab(on: Element, shiftKey = false): void {
  on.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab', shiftKey, bubbles: true, cancelable: true }));
}

function focusables(root: HTMLElement): HTMLElement[] {
  return [...root.querySelectorAll<HTMLElement>(
    'button:not([disabled]), input:not([disabled])')];
}

async function axeClean(root: HTMLElement): Promise<void> {
  const result = await axe.run(root, {
    // color-contrast needs real layout/paint (happy-dom has none); region complains about a
    // bare-mounted modal living outside landmarks, which is the harness, not the dialog.
    rules: { 'color-contrast': { enabled: false }, region: { enabled: false } }
  });
  expect(result.violations.map((v) => v.id)).toEqual([]);
}

describe('modal dialogs', () => {
  it('AuthDialog: axe-clean, Tab cycles within it', async () => {
    const root = mountIn(AuthDialog as never, {
      prompt: 'Password for host?', requestId: 'r1', onSubmit: vi.fn(() => true), onCancel: vi.fn(() => true), onTimeout: vi.fn()
    });
    await settled();
    pretendVisible(root);
    const items = focusables(root);
    expect(items.length).toBeGreaterThanOrEqual(3); // input, Cancel, Connect

    const first = items[0];
    const last = items[items.length - 1];
    last.focus();
    pressTab(last);
    expect(document.activeElement).toBe(first);
    first.focus();
    pressTab(first, true);
    expect(document.activeElement).toBe(last);

    await axeClean(root);
  });

  it('ConfirmReplaceServerDialog: axe-clean, Tab cycles within it', async () => {
    const root = mountIn(ConfirmReplaceServerDialog as never, {
      prompts: [
        {
          requestId: 'r1', connectionKey: 'ssh://host', localVersion: '2.0', remoteVersion: '1.0',
          prompt: 'Replace it?', question: 'VersionMismatch', timeoutMs: 60_000
        },
        {
          requestId: 'r2', connectionKey: 'wsl://Ubuntu', localVersion: '2.0', remoteVersion: '1.0',
          prompt: 'Replace it?', question: 'UnrecognizedHealth', timeoutMs: 60_000
        }
      ],
      attachedTo: (key: string) => (key === 'ssh://host' ? [{ id: 'd1', name: 'Desktop 1', processCount: 2 }] : []),
      onAnswer: vi.fn(), onAnswerAll: vi.fn(), onExpire: vi.fn(), onPutOff: vi.fn()
    });
    // Both connections are named, with what is attached to each.
    expect(root.textContent).toContain('ssh://host');
    expect(root.textContent).toContain('wsl://Ubuntu');
    expect(root.textContent).toContain('Desktop 1 (2 processes)');
    await settled();
    pretendVisible(root);
    const items = focusables(root);
    expect(items.length).toBeGreaterThanOrEqual(2); // Keep, Replace

    const first = items[0];
    const last = items[items.length - 1];
    last.focus();
    pressTab(last);
    expect(document.activeElement).toBe(first);
    first.focus();
    pressTab(first, true);
    expect(document.activeElement).toBe(last);

    await axeClean(root);
  });

  it('ReplaceServerChoiceDialog: axe-clean, Tab cycles within it', async () => {
    const root = mountIn(ReplaceServerChoiceDialog as never, {
      hosts: [
        { key: 'u@hub:22', label: 'hub', preview: parseReplacePreview({ total: 2, working: 1, idle: 1,
          terminals: [{ processId: 'p1', name: 'claude', state: 'working', cwd: '~/w' }, { processId: 'p2', name: 'bash', state: 'idle' }] }) },
        { key: 'u@b3:22', label: 'b3', preview: null, error: 'Could not ask' }
      ],
      onChoose: vi.fn(), onClose: vi.fn()
    });
    await settled();
    pretendVisible(root);
    const items = focusables(root);
    expect(items.length).toBe(3); // Keep, Replace now, Drain, then replace
    const first = items[0];
    const last = items[items.length - 1];
    last.focus();
    pressTab(last);
    expect(document.activeElement).toBe(first);
    await axeClean(root);
  });

  it('ConnectionAutocomplete popup: named, axe-clean, Tab cycles within it', async () => {
    const root = mountIn(ConnectionAutocomplete as never, {
      mode: 'popup',
      onSelectConnection: vi.fn(), onRunCommand: vi.fn(), onClose: vi.fn()
    });
    // The list is a correlated request sent on mount; answer it with the request's id, then
    // let the re-render land.
    await settled();
    const request = mockSend.mock.calls.find(([type]) => type === 'connections:list');
    expect(request).toBeDefined();
    const { correlationId } = request![1] as { correlationId: string };
    handlers.get('connections:list:result')?.forEach((h) => h({
      correlationId,
      connections: [
        { kind: 'ssh', name: 'prod', uri: 'ssh://prod' },
        { kind: 'wsl', name: 'Ubuntu', uri: 'wsl://Ubuntu' }
      ]
    }));
    // The reply resolves a promise the component awaits; let it resume before rendering.
    await Promise.resolve();
    await tick();
    pretendVisible(root);

    const dialog = root.querySelector('[role="dialog"]');
    expect(dialog).not.toBeNull();
    expect(dialog!.getAttribute('aria-label')).toBeTruthy();

    const items = focusables(root);
    expect(items.length).toBeGreaterThanOrEqual(3); // filter input + one button per entry

    const first = items[0];
    const last = items[items.length - 1];
    last.focus();
    pressTab(last);
    expect(document.activeElement).toBe(first);
    first.focus();
    pressTab(first, true);
    expect(document.activeElement).toBe(last);

    await axeClean(root);
  });
});
