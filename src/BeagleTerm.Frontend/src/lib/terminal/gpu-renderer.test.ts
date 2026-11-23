import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  attachGpuRenderer, createGpuVisibility, gpuRendererAllowed, MAX_CONTEXT_LOSSES, type GpuAddon
} from './gpu-renderer';

function fakeAddon() {
  let lost: (() => void) | undefined;
  const addon = {
    disposed: 0,
    unsubscribed: 0,
    onContextLoss(listener: () => void) {
      lost = listener;
      return { dispose: () => { addon.unsubscribed++; } };
    },
    dispose() { addon.disposed++; },
    loseContext() { lost?.(); }
  };
  return addon;
}

function fakeTerminal(throwOnLoad = false) {
  const loaded: GpuAddon[] = [];
  return {
    loaded,
    loadAddon(addon: GpuAddon) {
      if (throwOnLoad) throw new Error('WebGL2 not supported');
      loaded.push(addon);
    }
  };
}

describe('attachGpuRenderer', () => {
  it('a live terminal draws with WebGL', () => {
    const addon = fakeAddon();
    const terminal = fakeTerminal();
    const gpu = attachGpuRenderer(terminal, () => addon, true);
    expect(gpu.active).toBe(true);
    expect(terminal.loaded).toEqual([addon]);
  });

  it('releasing goes back to the DOM renderer once, however often it is asked', () => {
    const addon = fakeAddon();
    const gpu = attachGpuRenderer(fakeTerminal(), () => addon, true);
    gpu.release();
    gpu.release();
    expect(gpu.active).toBe(false);
    expect(addon.disposed).toBe(1);
    expect(addon.unsubscribed).toBe(1);
  });

  it('a lost context falls back to the DOM renderer instead of a blank terminal', () => {
    const addon = fakeAddon();
    const gpu = attachGpuRenderer(fakeTerminal(), () => addon, true);
    addon.loseContext();
    expect(gpu.active).toBe(false);
    expect(addon.disposed).toBe(1);
    gpu.release();
    expect(addon.disposed).toBe(1);
  });

  it('a browser without WebGL2 keeps the DOM renderer and does not throw', () => {
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    const addon = fakeAddon();
    const gpu = attachGpuRenderer(fakeTerminal(true), () => addon, true);
    expect(gpu.active).toBe(false);
    expect(addon.unsubscribed).toBe(1);
    expect(() => gpu.release()).not.toThrow();
    warn.mockRestore();
  });

  it('a terminal that will never stream, or a disallowed one, never creates a context', () => {
    const create = vi.fn(() => fakeAddon());
    expect(attachGpuRenderer(fakeTerminal(), undefined, true).active).toBe(false);
    expect(attachGpuRenderer(fakeTerminal(), create, false).active).toBe(false);
    expect(create).not.toHaveBeenCalled();
  });
});

describe('gpuRendererAllowed', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    delete (globalThis as { __beagleGpuTerminals?: unknown }).__beagleGpuTerminals;
  });

  it('is on for a person at the keyboard', () => {
    vi.stubGlobal('navigator', { webdriver: false });
    expect(gpuRendererAllowed()).toBe(true);
  });

  it('is off under automation in a dev build, unless a spec opts in', () => {
    vi.stubGlobal('navigator', { webdriver: true });
    expect(gpuRendererAllowed()).toBe(false);
    (globalThis as { __beagleGpuTerminals?: unknown }).__beagleGpuTerminals = true;
    expect(gpuRendererAllowed()).toBe(true);
  });
});

describe('attachGpuRenderer.acquire', () => {
  it('takes a fresh context after a release, and only one while active', () => {
    const addons: ReturnType<typeof fakeAddon>[] = [];
    const terminal = fakeTerminal();
    const gpu = attachGpuRenderer(terminal, () => { const a = fakeAddon(); addons.push(a); return a; }, true);
    gpu.acquire();
    expect(addons).toHaveLength(1);
    gpu.release();
    gpu.acquire();
    expect(gpu.active).toBe(true);
    expect(addons).toHaveLength(2);
    expect(addons[0].disposed).toBe(1);
  });

  it(`stays on the DOM renderer after ${MAX_CONTEXT_LOSSES} lost contexts`, () => {
    const addons: ReturnType<typeof fakeAddon>[] = [];
    const gpu = attachGpuRenderer(fakeTerminal(), () => { const a = fakeAddon(); addons.push(a); return a; }, true);
    for (let i = 0; i < MAX_CONTEXT_LOSSES; i++) {
      addons[addons.length - 1].loseContext();
      gpu.acquire();
    }
    expect(gpu.active).toBe(false);
    expect(addons).toHaveLength(MAX_CONTEXT_LOSSES);
  });

  it('a release by hand is not a lost context', () => {
    const addons: ReturnType<typeof fakeAddon>[] = [];
    const gpu = attachGpuRenderer(fakeTerminal(), () => { const a = fakeAddon(); addons.push(a); return a; }, true);
    for (let i = 0; i < MAX_CONTEXT_LOSSES + 2; i++) { gpu.release(); gpu.acquire(); }
    expect(gpu.active).toBe(true);
  });

  it('does not retry a browser without WebGL2', () => {
    let created = 0;
    const gpu = attachGpuRenderer(fakeTerminal(true), () => { created++; return fakeAddon(); }, true);
    gpu.acquire();
    expect(created).toBe(1);
    expect(gpu.active).toBe(false);
  });
});

describe('createGpuVisibility', () => {
  function harness() {
    const calls: string[] = [];
    const renderer = { acquire: () => calls.push('acquire'), release: () => calls.push('release') };
    const timers = new Map<number, () => void>();
    let next = 0;
    const policy = createGpuVisibility(renderer, 5000, {
      set: (fn) => { timers.set(++next, fn); return next; },
      clear: (h) => { timers.delete(h as number); }
    });
    const fire = () => { const fns = [...timers.values()]; timers.clear(); fns.forEach((f) => f()); };
    return { calls, policy, timers, fire };
  }

  it('acquires the moment it is seen', () => {
    const { calls, policy } = harness();
    policy.setVisible(true);
    expect(calls).toEqual(['acquire']);
  });

  it('releases only after it has stayed out of sight', () => {
    const { calls, policy, timers, fire } = harness();
    policy.setVisible(false);
    expect(calls).toEqual([]);
    expect(timers.size).toBe(1);
    fire();
    expect(calls).toEqual(['release']);
  });

  it('a quick look away and back keeps the context', () => {
    const { calls, policy, timers } = harness();
    policy.setVisible(false);
    policy.setVisible(true);
    expect(timers.size).toBe(0);
    expect(calls).toEqual(['acquire']);
  });

  it('repeated hides do not stack timers', () => {
    const { policy, timers } = harness();
    policy.setVisible(false);
    policy.setVisible(false);
    expect(timers.size).toBe(1);
  });

  it('retire releases now and ignores everything after', () => {
    const { calls, policy, timers, fire } = harness();
    policy.setVisible(false);
    policy.retire();
    expect(timers.size).toBe(0);
    policy.setVisible(true);
    fire();
    expect(calls).toEqual(['release']);
  });

  it('dispose cancels a pending release without touching the renderer', () => {
    const { calls, policy, timers } = harness();
    policy.setVisible(false);
    policy.dispose();
    expect(timers.size).toBe(0);
    policy.setVisible(true);
    expect(calls).toEqual([]);
  });
});
