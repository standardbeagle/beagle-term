import { describe, it, expect, vi, afterEach } from 'vitest';
import { attachGpuRenderer, gpuRendererAllowed, type GpuAddon } from './gpu-renderer';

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
