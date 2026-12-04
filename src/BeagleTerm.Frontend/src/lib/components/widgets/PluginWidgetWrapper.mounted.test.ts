// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL wrapper; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: () => () => {},
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import { mount, unmount, tick } from 'svelte';
import PluginWidgetWrapper from './PluginWidgetWrapper.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

// A plugin component is any Svelte 5 component: a function of (anchor, props). These stand in for
// one without compiling a .svelte file, and see exactly the props the wrapper passes.
const api = { name: 'test-api' } as never;

function render(component: unknown, data: Record<string, unknown>) {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PluginWidgetWrapper as never, {
    target: host,
    props: { data, component, pluginName: 'acme-plugin', api }
  }) as Record<string, unknown>;
  return host;
}

describe('PluginWidgetWrapper', () => {
  it('renders the plugin component with its data and api, badged with the plugin name', async () => {
    const seen: Record<string, unknown>[] = [];
    const Good = (anchor: Node, props: Record<string, unknown>) => {
      seen.push(props);
      const span = document.createElement('span');
      span.className = 'plugin-out';
      span.textContent = String((props.data as Record<string, unknown>).label);
      anchor.parentNode!.insertBefore(span, anchor);
    };
    const el = render(Good, { label: 'hello' });
    await until(() => el.querySelector('.plugin-out') !== null, 'the plugin output');
    expect(el.querySelector('.plugin-out')?.textContent).toBe('hello');
    expect(el.querySelector('.plugin-badge')?.textContent).toBe('acme-plugin');
    expect(seen[0].api).toBe(api);
  });

  it('a plugin that throws is contained: the fallback names the plugin and the error', async () => {
    const Bad = () => { throw new Error('plugin exploded'); };
    const el = render(Bad, {});
    await until(() => el.querySelector('.plugin-error') !== null, 'the fallback');
    expect(text(el)).toContain('Plugin error (acme-plugin)');
    expect(text(el)).toContain('plugin exploded');
    expect(el.querySelector('.plugin-retry')).not.toBeNull();
  });
});
