// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// The mounted tests at the end mount the REAL widget; force Svelte's client build (see file-editor.test.ts).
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

const { openPage } = vi.hoisted(() => ({ openPage: vi.fn(async (_req: unknown) => {}) }));
vi.mock('$lib/stores/browser-open', () => ({ openPage }));

import { mount, unmount, tick } from 'svelte';
import ServerReadyWidget from './ServerReadyWidget.svelte';
import { HANG_MS } from '../../../test-setup/test-timeouts';

/**
 * ServerReadyWidget accepts a `data: Record<string, unknown>` prop and derives:
 *   url       = data.url as string ?? ''
 *   port      = data.port as number | undefined
 *   framework = data.framework as string | undefined
 *
 * These derivations determine what the component renders:
 *   - url is always shown in the button (empty string if missing)
 *   - port is conditionally shown when truthy
 *   - framework badge is conditionally shown when truthy
 *   - openUrl() calls window.open only when url is non-empty
 *
 * The first two blocks test a copy of the derivation logic; the mounted block at the end
 * renders the real component (happy-dom).
 */

/** Mirrors the component's derived-value logic. */
function deriveProps(data: Record<string, unknown>) {
  const url = (data.url as string) ?? '';
  const port = data.port as number | undefined;
  const framework = data.framework as string | undefined;
  return { url, port, framework };
}

/** Mirrors the component's openUrl guard. */
function wouldOpen(url: string): boolean {
  return !!url;
}

describe('ServerReadyWidget derived values', () => {
  it('extracts url, port, and framework from valid data', () => {
    const { url, port, framework } = deriveProps({
      url: 'http://localhost:3000',
      port: 3000,
      framework: 'Vite',
    });
    expect(url).toBe('http://localhost:3000');
    expect(port).toBe(3000);
    expect(framework).toBe('Vite');
  });

  it('defaults url to empty string when missing', () => {
    const { url } = deriveProps({});
    expect(url).toBe('');
  });

  it('defaults url to empty string when null', () => {
    const { url } = deriveProps({ url: null });
    expect(url).toBe('');
  });

  it('returns undefined port when not provided', () => {
    const { port } = deriveProps({});
    expect(port).toBeUndefined();
  });

  it('returns undefined framework when not provided', () => {
    const { framework } = deriveProps({});
    expect(framework).toBeUndefined();
  });

  it('handles port as zero (falsy number)', () => {
    const { port } = deriveProps({ port: 0 });
    expect(port).toBe(0);
  });

  it('handles empty string url', () => {
    const { url } = deriveProps({ url: '' });
    expect(url).toBe('');
  });

  it('handles empty string framework', () => {
    const { framework } = deriveProps({ framework: '' });
    expect(framework).toBe('');
  });

  it('ignores extra fields in data', () => {
    const { url, port, framework } = deriveProps({
      url: 'http://localhost:8080',
      port: 8080,
      framework: 'Next.js',
      extra: 'ignored',
      nested: { a: 1 },
    });
    expect(url).toBe('http://localhost:8080');
    expect(port).toBe(8080);
    expect(framework).toBe('Next.js');
  });
});

describe('ServerReadyWidget openUrl guard', () => {
  it('allows open when url is a valid string', () => {
    expect(wouldOpen('http://localhost:3000')).toBe(true);
  });

  it('blocks open when url is empty', () => {
    expect(wouldOpen('')).toBe(false);
  });
});

// ---- Mounted: the real component, not a mirror of its logic ----

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

afterEach(async () => {
  if (mounted) { await unmount(mounted); mounted = null; }
  host?.remove();
  host = null;
  openPage.mockClear();
});

function render(data: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ServerReadyWidget as never, { target: host, props: { data } }) as Record<string, unknown>;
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

describe('ServerReadyWidget (mounted)', () => {
  it('renders the ServerReadyPayload shape and opens the url with the ids the payload names', async () => {
    const el = render({
      url: 'http://localhost:5173/', port: 5173, framework: 'Vite',
      sessionManagerId: 'sm-1', processId: 'p-1'
    });
    await until(() => text(el).includes('Server Ready'), 'the header');
    expect(text(el)).toContain('Vite');
    expect(text(el)).toContain('http://localhost:5173/');
    expect(text(el)).toContain(':5173');

    (el.querySelector('.url-link') as HTMLButtonElement).click();
    expect(openPage).toHaveBeenCalledWith({
      url: 'http://localhost:5173/', sessionManagerId: 'sm-1', sessionId: undefined, processId: 'p-1'
    });
  });

  it('with no url nothing opens, and no port or framework badge is drawn', async () => {
    const el = render({ port: 0 });
    await until(() => text(el).includes('Server Ready'), 'the header');
    expect(el.querySelector('.framework-badge')).toBeNull();
    expect(el.querySelector('.port-label')).toBeNull();
    (el.querySelector('.url-link') as HTMLButtonElement).click();
    expect(openPage).not.toHaveBeenCalled();
  });

  it('drops a non-string session id rather than passing it on', async () => {
    const el = render({ url: 'http://127.0.0.1:3000', sessionManagerId: 42 });
    await until(() => el.querySelector('.url-link') !== null, 'the link');
    (el.querySelector('.url-link') as HTMLButtonElement).click();
    expect(openPage).toHaveBeenCalledWith(expect.objectContaining({ url: 'http://127.0.0.1:3000', sessionManagerId: undefined }));
  });
});
