// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL widget; force Svelte's client build (see file-editor.test.ts).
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
import Widget from './CompilationErrorWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(Widget as never, { target: host, props: { data } }) as Record<string, unknown>;
  return host;
}

function text(el: HTMLElement = host!): string {
  return (el.textContent ?? '').replace(/\s+/g, ' ').trim();
}

/** Bounded poll: textContent is empty right after mount, and a missed render must fail, not hang. */
async function until(pred: () => boolean, what: string, ms = HANG_MS): Promise<void> {
  const deadline = Date.now() + ms;
  while (!pred()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}; rendered: "${host ? text(host) : ''}"`);
    await tick();
    await new Promise((r) => setTimeout(r, 5));
  }
}

// Shape of CompilationErrorPayload (NotificationTypes.cs).
describe('CompilationErrorWidget', () => {
  it('renders code, message and file:line:column', async () => {
    const el = render({
      file: 'src/app.ts', line: 12, column: 5, code: 'TS2322',
      errorMessage: "Type 'string' is not assignable to type 'number'."
    });
    await until(() => text(el).includes('TS2322'), 'the code');
    expect(text(el)).toContain("Type 'string' is not assignable to type 'number'.");
    expect(el.querySelector('.location code')?.textContent).toBe('src/app.ts:12:5');
  });

  it('falls back to `message`, and draws no location without a file', async () => {
    const el = render({ message: 'linker failed', line: 3 });
    await until(() => text(el).includes('linker failed'), 'the message');
    expect(el.querySelector('.location')).toBeNull();
    expect(el.querySelector('.error-code')).toBeNull();
  });

  it('an empty payload renders the icon alone', async () => {
    const el = render({});
    await until(() => text(el).length > 0, 'any render');
    expect(text(el)).toBe('✗');
  });
});
