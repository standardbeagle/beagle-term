// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL viewer; force Svelte's client build (see file-editor.test.ts).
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

const { handlers, mockSend } = vi.hoisted(() => ({
  handlers: new Map<string, Set<(payload: unknown) => void>>(),
  mockSend: vi.fn()
}));
vi.mock('$lib/stores/messages', () => ({
  send: (...args: unknown[]) => mockSend(...args),
  on: (type: string, handler: (payload: unknown) => void) => {
    if (!handlers.has(type)) handlers.set(type, new Set());
    handlers.get(type)!.add(handler);
    return () => handlers.get(type)?.delete(handler);
  },
  onConnectionChange: () => () => {},
  discardQueued: () => {}
}));

import MarkdownViewer from './MarkdownViewer.svelte';
import type { ViewerCache } from '$lib/stores/desktop-overlay.svelte';

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;

function mountViewer(props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(MarkdownViewer as never, { target: host, props }) as Record<string, unknown>;
  return host;
}

function destroy() {
  if (mounted) { void unmount(mounted); mounted = null; }
}

afterEach(() => {
  destroy();
  host?.remove();
  handlers.clear();
  mockSend.mockReset();
  delete (window as unknown as Record<string, unknown>).__mdPwned;
});

function deliver(type: string, payload: unknown) {
  for (const h of [...(handlers.get(type) ?? [])]) h(payload);
}

function sentRequest(method: string): Record<string, any> {
  const call = mockSend.mock.calls.find((c) => c[0] === method);
  expect(call, `${method} was sent`).toBeTruthy();
  return call![1];
}

async function settle() {
  await tick();
  await Promise.resolve();
  await tick();
}

const DOC_PATH = '/home/me/work/docs/README.md';
const FILE_URL = 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fhome%2Fme%2Fwork%2Fdocs%2FREADME.md&session=owner-sm';

const SAMPLE = [
  '# Bifrost 🚀',
  '',
  'Energy: $E=mc^2$.',
  '',
  '$$\\int_0^1 x\\,dx$$',
  '',
  '```',
  '├── src',
  '└── docs',
  '```',
  '',
  '<script>window.__mdPwned = true</script>',
  '',
  '<img src=x onerror="window.__mdPwned = true">',
  '',
  '[run](javascript:window.__mdPwned=true) [site](https://example.com/) [guide](../guide/intro.md#setup) [top](#bifrost)',
  '',
  '![diagram](img/arch.png) ![tracker](https://evil.example/pixel.gif)',
  '',
  '- [x] done',
].join('\n');

async function openWith(content: string, extra: Record<string, unknown> = {}, reply: Record<string, unknown> = {}) {
  const onCacheChange = vi.fn();
  const cache = { resolvedViewer: 'markdown', iframeUrl: '', fileUrl: FILE_URL, searchTerm: '', expandedPaths: new Set<string>() } as ViewerCache;
  const el = mountViewer({ filePath: DOC_PATH, sessionId: 'owner-sm', cache, onCacheChange, ...extra });
  await settle();
  const req = sentRequest('view:readFile');
  deliver('view:fileContent', { path: DOC_PATH, content, truncated: false, totalSize: content.length, correlationId: req.correlationId, ...reply });
  await settle();
  return { el, req, onCacheChange };
}

describe('MarkdownViewer (mounted)', () => {
  beforeEach(() => {
    mockSend.mockReset();
  });

  it('reads the document through its owner session, by its absolute path', async () => {
    const { req } = await openWith('# hi');
    expect(req.path).toBe(DOC_PATH);
    expect(req.sessionId).toBe('owner-sm');
    expect(req.correlationId).toBeTruthy();
    expect(typeof req.maxSize).toBe('number');
  });

  it('renders headings, KaTeX math and code blocks with the text intact', async () => {
    const { el } = await openWith(SAMPLE);
    const body = el.querySelector('.markdown-body')!;
    expect(body.querySelector('h1')?.textContent).toContain('Bifrost 🚀');
    expect(body.querySelector('h1')?.id).toBe('md-bifrost');
    expect(body.querySelectorAll('.katex').length).toBeGreaterThanOrEqual(2);
    expect(body.querySelector('.math-display .katex')).not.toBeNull();
    expect(body.querySelector('.code-block pre')?.textContent).toContain('├── src');
    // Copy, never Insert: a file must not type into the prompt.
    expect(body.querySelector('[data-action="copy"]')).not.toBeNull();
    expect(body.querySelector('[data-action="insert"]')).toBeNull();
  });

  it('sanitizes: no script, no handler, no javascript: link, no form control', async () => {
    const { el } = await openWith(SAMPLE);
    const body = el.querySelector('.markdown-body')!;
    expect(body.querySelector('script')).toBeNull();
    expect(body.innerHTML).not.toMatch(/onerror/i);
    expect(body.innerHTML).not.toMatch(/javascript:/i);
    expect(body.querySelector('input')).toBeNull();
    expect(body.querySelector('.task-box.checked')).not.toBeNull();
    await new Promise((r) => setTimeout(r, 0));
    expect((window as unknown as Record<string, unknown>).__mdPwned).toBeUndefined();
  });

  it('loads relative images from the host through the session file URL, and not remote ones', async () => {
    const { el } = await openWith(SAMPLE);
    const imgs = [...el.querySelectorAll('.markdown-body img')] as HTMLImageElement[];
    const local = imgs.find((i) => i.alt === 'diagram')!;
    const remote = imgs.find((i) => i.alt === 'tracker')!;
    const url = new URL(local.getAttribute('src')!);
    expect(url.origin).toBe('http://127.0.0.1:5555');
    expect(url.searchParams.get('path')).toBe('/home/me/work/docs/img/arch.png');
    expect(url.searchParams.get('session')).toBe('owner-sm');
    expect(remote.getAttribute('src')).toBeNull();
    expect(remote.classList.contains('md-image-blocked')).toBe(true);
    expect(remote.getAttribute('title')).toBe('https://evil.example/pixel.gif');
    expect(el.textContent).toContain('not loaded');
  });

  it('never lets a link navigate the window', async () => {
    const onOpenUrl = vi.fn();
    const onOpenFile = vi.fn();
    const { el } = await openWith(SAMPLE, { onOpenUrl, onOpenFile });
    const link = (text: string) => [...el.querySelectorAll('.markdown-body a')].find((a) => a.textContent === text) as HTMLAnchorElement;
    const click = (a: Element) => {
      const ev = new MouseEvent('click', { bubbles: true, cancelable: true });
      a.dispatchEvent(ev);
      return ev.defaultPrevented;
    };

    expect(click(link('site'))).toBe(true);
    expect(onOpenUrl).toHaveBeenCalledWith('https://example.com/');

    expect(click(link('guide'))).toBe(true);
    expect(onOpenFile).toHaveBeenCalledWith('/home/me/work/guide/intro.md');

    const run = link('run');
    // Stripped by the sanitizer; if any href survived, the click is still swallowed.
    expect(run.getAttribute('href') ?? '').not.toMatch(/javascript:/i);
    expect(click(run)).toBe(true);

    expect(click(link('top'))).toBe(true);
    expect(onOpenUrl).toHaveBeenCalledTimes(1);
    expect(onOpenFile).toHaveBeenCalledTimes(1);
  });

  it('toggles to the raw source and remembers it in the cache', async () => {
    const { el, onCacheChange } = await openWith(SAMPLE);
    const toggle = [...el.querySelectorAll('button')].find((b) => b.textContent?.trim() === 'Raw')!;
    toggle.click();
    await settle();
    const raw = el.querySelector('.markdown-raw')!;
    expect(raw.textContent).toContain('$E=mc^2$');
    expect(raw.textContent).toContain('<script>');
    expect(el.querySelector('.markdown-body')).toBeNull();
    expect(el.querySelector('script')).toBeNull();
    const last = onCacheChange.mock.calls.at(-1)![0] as ViewerCache;
    expect(last.markdownRaw).toBe(true);
    expect(last.content).toBe(SAMPLE);
  });

  it('says when it shows only a prefix of the file', async () => {
    const { el } = await openWith('# big', {}, { truncated: true, totalSize: 12 * 1024 * 1024 });
    expect(el.textContent).toMatch(/Truncated: showing the first 5(\.0)? MB of 12(\.0)? MB/);
  });

  it('shows the host error from a correlated reply', async () => {
    const { el } = await openWith('', {}, { content: undefined, error: 'File not found' });
    expect(el.querySelector('.error-message')?.textContent).toBe('File not found');
  });

  it('renders from the cache without reading again after a remount', async () => {
    const cache = {
      resolvedViewer: 'markdown', iframeUrl: '', searchTerm: '', expandedPaths: new Set<string>(),
      content: '# Cached', markdownRaw: false,
    } as ViewerCache;
    const el = mountViewer({ filePath: DOC_PATH, sessionId: 'owner-sm', cache, onCacheChange: vi.fn() });
    await settle();
    expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(false);
    expect(el.querySelector('.markdown-body h1')?.textContent).toBe('Cached');
  });
});
