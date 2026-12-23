// @vitest-environment happy-dom
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', async (original) => ({
  ...(await original<typeof import('$lib/stores/messages')>()),
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => { handlers.get(type)?.delete(handler); };
  },
  discardQueued: vi.fn(),
  onConnectionChange: () => () => {}
}));

// Mounts the REAL input; force Svelte's client build (see file-editor.test.ts).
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

import { mount, unmount, tick } from 'svelte';
import CommandInput from './CommandInput.svelte';
import { launchConfirms } from '$lib/stores/launch-confirm.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { inputMode } from '$lib/stores/input-mode.svelte';
import { sessionManagerStore, EPHEMERAL_SESSION } from '$lib/stores/session-manager.svelte';

/** The last command's error on the bar: its X, and Escape as the last thing Escape does there. */
let host: HTMLElement;
let mounted: Record<string, unknown>;
let line = '';

const emit = (type: string, payload: unknown) => handlers.get(type)?.forEach((h) => h(payload));
const message = () => host.querySelector('[data-testid="command-failed"]');
const input = () => host.querySelector<HTMLTextAreaElement>('textarea.input')!;
function press(key: string, init: KeyboardEventInit = {}) {
  const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...init });
  input().dispatchEvent(event);
  return event;
}
async function fail(executionId: string) {
  emit('sm:exec:started', { sessionId: 'sm-1', executionId });
  emit('sm:complete', { sessionId: 'sm-1', executionId, exitCode: 1, cwd: '/w', commandFailure: { kind: 'failed', command: 'make', cwd: '/w', exitCode: 2 } });
  await tick();
}

beforeEach(async () => {
  line = '';
  handlers.clear();
  sessionManagerStore.cleanup();
  sessionManagerStore.initialize();
  const connecting = sessionManagerStore.createSessionManager('local', null, undefined, EPHEMERAL_SESSION);
  const { correlationId } = mockSend.mock.calls.at(-1)![1] as { correlationId: string };
  emit('sm:connected', { correlationId, sessionManagerId: 'sm-1', cwd: '/w', env: {}, shell: '/bin/bash' });
  await connecting;
  vi.spyOn(desktopStore, 'activeForegroundProcess', 'get')
    .mockReturnValue({ id: 'p1', type: 'powershell', sessionManagerId: 'sm-1' } as never);
  // Its own session is up: until then the line is disabled, and a disabled field takes no focus.
  vi.spyOn(desktopStore, 'isSessionReady', 'get').mockReturnValue(true);
  vi.spyOn(desktopStore, 'inputBuffer', 'get').mockImplementation(() => line);
  vi.spyOn(desktopStore, 'setInput').mockImplementation((v: string) => { line = v; });
  host = document.createElement('div');
  document.body.appendChild(host);
  const overlay = { activeOverlay: null, openOverlay: vi.fn(), closeOverlay: vi.fn() };
  mounted = mount(CommandInput, { target: host, props: { desktopId: 'd1' } as never, context: new Map([['overlay-manager', overlay]]) }) as Record<string, unknown>;
  await fail('e1');
});

afterEach(() => {
  unmount(mounted);
  launchConfirms.reset();
  host.remove();
  inputMode.note('mouse');
  vi.restoreAllMocks();
});

describe("clearing the last command's error from the bar", () => {
  it('one press of its X clears it and gives the line the keyboard; the next error shows', async () => {
    expect(message()?.textContent).toContain('failed (exit 2)');
    const clear = host.querySelector<HTMLButtonElement>('[data-testid="command-failed-clear"]')!;
    expect(clear.getAttribute('aria-label')).toBe('Clear this error');
    expect(clear.title).toContain('Esc');
    clear.click();
    await tick();
    expect(message()).toBeNull();
    expect(host.querySelector('.command-input')!.classList.contains('command-failed')).toBe(false);
    expect(document.activeElement).toBe(input());
    await fail('e2');
    expect(message()).not.toBeNull();
  });

  it('a touch on the X does not raise the on-screen keyboard', async () => {
    inputMode.note('touch');
    expect(input().disabled).toBe(false);
    host.querySelector<HTMLButtonElement>('[data-testid="command-failed-clear"]')!.click();
    await tick();
    expect(message()).toBeNull();
    expect(document.activeElement).not.toBe(input());
  });

  it('Escape on an empty line clears it, and does nothing more once it is gone', async () => {
    expect(press('Escape').defaultPrevented).toBe(true);
    await tick();
    expect(message()).toBeNull();
    expect(press('Escape').defaultPrevented).toBe(false);
  });

  it('Escape with a line typed clears the line first, then the error', async () => {
    line = 'git sta';
    press('Escape');
    await tick();
    expect(line).toBe('');
    expect(message()).not.toBeNull();
    press('Escape');
    await tick();
    expect(message()).toBeNull();
  });

  it('Escape answers the launch question first', async () => {
    const cancel = vi.spyOn(desktopStore, 'cancelLaunch').mockImplementation((id: string) => { launchConfirms.close(id); });
    launchConfirms.open({ executionId: 'x1', sessionManagerId: 'sm-1', program: 'claude', verb: 'cd', cwd: '/w' });
    await tick();
    press('Escape');
    await tick();
    expect(cancel).toHaveBeenCalledWith('x1');
    expect(message()).not.toBeNull();
    press('Escape');
    await tick();
    expect(message()).toBeNull();
  });

  it('Escape closes an open completion list first, then the typed line, then the error', async () => {
    line = '/s';
    press(' ', { ctrlKey: true });
    await tick();
    expect(host.querySelector('[role="listbox"]')).not.toBeNull();
    press('Escape');
    await tick();
    expect(host.querySelector('[role="listbox"]')).toBeNull();
    expect(line).toBe('/s');
    press('Escape');
    await tick();
    expect(line).toBe('');
    expect(message()).not.toBeNull();
    press('Escape');
    await tick();
    expect(message()).toBeNull();
  });

  it('Escape in the reverse search closes the search first', async () => {
    press('r', { ctrlKey: true });
    await tick();
    expect(host.querySelector('.command-input')!.classList.contains('searching')).toBe(true);
    press('Escape');
    await tick();
    expect(message()).not.toBeNull();
    press('Escape');
    await tick();
    expect(message()).toBeNull();
  });

  it('marks the Escape it used, so a panel beside it does not close on the same press', async () => {
    const seen: boolean[] = [];
    const panel = (e: KeyboardEvent) => { seen.push(e.defaultPrevented); };
    window.addEventListener('keydown', panel);
    try {
      press('Escape');
      await tick();
      press('Escape');
    } finally {
      window.removeEventListener('keydown', panel);
    }
    expect(seen).toEqual([true, false]);
  });

  it('a press on the X leaves the keyboard where it is, as a tap while typing must', () => {
    const down = new MouseEvent('mousedown', { bubbles: true, cancelable: true });
    host.querySelector('[data-testid="command-failed-clear"]')!.dispatchEvent(down);
    expect(down.defaultPrevented).toBe(true);
  });

  it('leaves Escape to an input method that is composing', async () => {
    line = 'git';
    press('Escape', { isComposing: true });
    await tick();
    expect(line).toBe('git');
    line = '';
    press('Escape', { isComposing: true });
    await tick();
    expect(message()).not.toBeNull();
  });
});
