// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL viewer components; force Svelte's client build (see file-editor.test.ts).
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

// The bus is stubbed; rpc.ts (the layer under test) is real, so correlation ids, abort and
// subscription cleanup are exercised for real.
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
  getConnectionStatus: () => 'connected',
  discardQueued: () => {}
}));

// The viewer must take its owner from props. If it reaches for the active session instead, this
// poisoned value shows up on the wire.
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { activeSessionId: 'ACTIVE-TAB-SESSION' }
}));

// Where a viewer looked, as a person names the host: the session it read through, else its recorded host.
vi.mock('$lib/stores/viewer-host-lookup', () => ({
  viewerHostLabel: (sessionId: string | null, host?: { uri: string } | null) =>
    sessionId === 'owner-sm' ? 'buildhub' : host?.uri === 'workspace://me@buildhub' ? 'buildhub (recorded)' : 'tablet'
}));

import ViewerOverlay from './ViewerOverlay.svelte';
import TreeViewer from './TreeViewer.svelte';
import { shownIn } from '../../../test-setup/program-page';
import { HANG_MS } from '../../../test-setup/test-timeouts';

let host: HTMLElement;
let mounted: Record<string, unknown> | null = null;

function mountIn(component: never, props: Record<string, unknown>): HTMLElement {
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(component, { target: host, props }) as Record<string, unknown>;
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

describe('ViewerOverlay (mounted)', () => {
  const onClose = vi.fn();
  const onCacheChange = vi.fn();

  beforeEach(() => {
    onClose.mockReset();
    onCacheChange.mockReset();
  });

  it('asks about the file through its owner session, with a correlation id', async () => {
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const req = sentRequest('view:open');
    expect(req.sessionId).toBe('owner-sm');
    expect(req.sessionId).not.toBe('ACTIVE-TAB-SESSION');
    expect(typeof req.correlationId).toBe('string');
    expect(req.correlationId).not.toBe('');
  });

  it('ignores replies that are not its own, even for the same path', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');

    // Another viewer's answer for the same path, and an id-less broadcast.
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId: 'someone-else' });
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain' });
    await settle();
    expect(el.querySelector('[data-testid="text-viewer"]')).toBeNull();
    expect(el.querySelector('.loading-state')).not.toBeNull();

    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(el.querySelector('[data-testid="text-viewer"]')).not.toBeNull();
  });

  it('renders the preview in an empty sandbox pointing at the owner session file', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/page.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/page.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId });
    // It needs a file beside it, and nothing here can serve that.
    await vi.waitFor(() => expect(sentRequest('view:readFile')).toBeTruthy(), { timeout: HANG_MS });
    const content = '<!doctype html><img src="shot.png">';
    deliver('view:fileContent', { path: '/srv/page.html', content, truncated: false, totalSize: content.length, correlationId: sentRequest('view:readFile').correlationId });
    await vi.waitFor(() => expect(el.querySelector('iframe')).not.toBeNull(), { timeout: HANG_MS });

    const frame = el.querySelector('iframe')!;
    expect(frame.getAttribute('sandbox')).toBe('');
    expect(frame.getAttribute('src')).toContain('session=owner-sm');
    expect(onCacheChange).toHaveBeenCalledTimes(1);
  });

  it('draws a page with everything in it here: no server, no address', async () => {
    const onServeHtml = vi.fn(async () => ({ ok: true as const }));
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/report.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onServeHtml
    });
    await settle();
    deliver('view:info', { path: '/srv/report.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId: sentRequest('view:open').correlationId });
    await vi.waitFor(() => expect(sentRequest('view:readFile')).toBeTruthy(), { timeout: HANG_MS });
    const content = '<!doctype html><title>Report</title><style>h1{color:teal}</style><h1>Slim</h1>';
    deliver('view:fileContent', { path: '/srv/report.html', content, truncated: false, totalSize: content.length, correlationId: sentRequest('view:readFile').correlationId });

    await vi.waitFor(() => expect(shownIn(el.querySelector('[data-testid="page-reader"] iframe'))).toContain('<h1>Slim</h1>'), { timeout: HANG_MS });
    expect(el.querySelector('iframe')!.getAttribute('sandbox')).toBe('allow-scripts');
    expect(onServeHtml).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('opens an html page that loads other files as a served page in a browser panel, and gives way to it', async () => {
    const onServeHtml = vi.fn(async () => ({ ok: true as const }));
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/gallery/index.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onServeHtml
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/gallery/index.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId });
    await settle();

    await vi.waitFor(() => expect(onServeHtml).toHaveBeenCalledWith('/srv/gallery/index.html', 'owner-sm'), { timeout: HANG_MS });
    await vi.waitFor(() => expect(onClose).toHaveBeenCalled(), { timeout: HANG_MS });
  });

  it('keeps an html page it could not serve, rendered inert, and says why', async () => {
    const onServeHtml = vi.fn(async () => ({ ok: false as const, reason: 'Install python3 to serve static files' }));
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/gallery/index.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onServeHtml
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/gallery/index.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId });

    await vi.waitFor(() => expect(el.querySelector('[data-testid="viewer-html-serve-note"]')?.textContent)
      .toContain('Install python3'), { timeout: HANG_MS });
    expect(el.querySelector('iframe')!.getAttribute('sandbox')).toBe('');
    expect(onClose).not.toHaveBeenCalled();
    // The source is still one click away.
    expect([...el.querySelectorAll('button')].some((b) => b.textContent?.trim() === 'Source')).toBe(true);
  });

  it('does not serve a page that is not html', async () => {
    const onServeHtml = vi.fn(async () => ({ ok: true as const }));
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onServeHtml
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(onServeHtml).not.toHaveBeenCalled();
  });

  it('loads from the backend file server when it offers one', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/clip.mkv', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/clip.mkv', exists: true, viewerType: 'media', mimeType: 'video/x-matroska', correlationId,
      fileUrl: 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fclip.mkv&session=owner-sm'
    });
    await settle();

    // A video plays in the app's own <video>, never a frame (which downloaded what it could not show).
    expect(el.querySelector('iframe')).toBeNull();
    expect(el.querySelector('video')!.getAttribute('src')).toBe(
      'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fclip.mkv&session=owner-sm');
  });

  it('falls back to the page route when the backend gives no file URL', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/clip.mp4', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/clip.mp4', exists: true, viewerType: 'media', mimeType: 'video/mp4', correlationId, fileUrl: null
    });
    await settle();

    expect(el.querySelector('video')!.getAttribute('src')).toContain('/session-file?');
  });

  it('leaves no subscription behind and applies nothing after destroy', async () => {
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    expect([...handlers.values()].some((s) => s.size > 0)).toBe(true);

    destroy();
    await settle();
    expect([...handlers.values()].every((s) => s.size === 0)).toBe(true);

    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(onCacheChange).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });

  /**
   * The Escape listener is on `window`, and every desktop's overlay stack stays mounted while
   * hidden. Unscoped, one Escape closed the viewer on every desktop and fired from any input.
   */
  describe('Escape scoping', () => {
    const props = () => ({
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    const escape = (target: EventTarget) =>
      target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));

    it('closes on Escape when nothing else is focused', async () => {
      mountIn(ViewerOverlay as never, props());
      await settle();
      escape(document.body);
      expect(onClose).toHaveBeenCalledTimes(1);
    });

    it('does not close a viewer on a desktop that is not the active one', async () => {
      host = document.createElement('div');
      document.body.appendChild(host);
      mounted = mount(ViewerOverlay as never, {
        target: host,
        props: props(),
        context: new Map([[
          'desktop-lifecycle',
          { isActive: false, onHide: () => () => {}, onShow: () => () => {} }
        ]])
      }) as Record<string, unknown>;
      await settle();
      escape(document.body);
      expect(onClose).not.toHaveBeenCalled();
    });

    it('does not close while another layer of its desktop is on top', async () => {
      mountIn(ViewerOverlay as never, { ...props(), topmost: false });
      await settle();
      escape(document.body);
      expect(onClose).not.toHaveBeenCalled();
    });

    it('ignores Escape typed into an input outside its own stack', async () => {
      mountIn(ViewerOverlay as never, props());
      await settle();
      const elsewhere = document.createElement('input');
      document.body.appendChild(elsewhere);
      try {
        escape(elsewhere);
        expect(onClose).not.toHaveBeenCalled();
      } finally {
        elsewhere.remove();
      }
    });

    it('ignores an Escape something closer to the key already handled', async () => {
      const el = mountIn(ViewerOverlay as never, props());
      await settle();
      const inner = el.querySelector('.viewer-overlay')!;
      inner.addEventListener('keydown', (e) => e.preventDefault(), { once: true });
      escape(inner);
      expect(onClose).not.toHaveBeenCalled();

      escape(inner);
      expect(onClose).toHaveBeenCalledTimes(1);
    });
  });

  it('sends the path as typed and adopts the host-resolved absolute path', async () => {
    const onResolvedPath = vi.fn();
    const el = mountIn(ViewerOverlay as never, {
      filePath: 'notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onResolvedPath
    });
    await settle();
    const req = sentRequest('view:open');
    // No cwd joining here: the host resolves against the owner's live working directory.
    expect(req.path).toBe('notes.txt');
    expect(req.cwd).toBeUndefined();
    deliver('view:info', {
      path: '/home/me/work/docs/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId: req.correlationId
    });
    await settle();

    // The text is read by the resolved path, not the typed one.
    await vi.waitFor(() => expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(true), { timeout: HANG_MS });
    expect(sentRequest('view:readFile').path).toBe('/home/me/work/docs/notes.txt');
    expect(el.querySelector('[data-testid="text-viewer"]')).not.toBeNull();
    // The cache is handed back first, so the remount the parent's pin causes renders from it.
    expect(onCacheChange).toHaveBeenCalledTimes(1);
    expect(onResolvedPath).toHaveBeenCalledWith('/home/me/work/docs/notes.txt');
    expect(onCacheChange.mock.invocationCallOrder[0]).toBeLessThan(onResolvedPath.mock.invocationCallOrder[0]);
  });

  it('hands every cache save back with the binding it was mounted on', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', binding: 7, cache: null, onCacheChange, onClose
    });
    await settle();
    const req = sentRequest('view:open');
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId: req.correlationId });
    await settle();
    expect(el.querySelector('[data-testid="text-viewer"]')).not.toBeNull();
    expect(onCacheChange).toHaveBeenCalledWith(expect.objectContaining({ resolvedViewer: 'text' }), 7);
  });

  it('fetches when it mounted with no cache, even if a cache lands before it starts', async () => {
    // The previous file's viewer saves its cache as it is torn down, and that save can land
    // after this instance was created but before its onMount ran.
    // A plain props object: not reactive, but read live, which is what the race needs.
    const props: Record<string, unknown> = {
      filePath: '/srv/other.md', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    };
    const el = mountIn(ViewerOverlay as never, props);
    props.cache = { resolvedViewer: 'markdown', iframeUrl: '', content: '# previous', searchTerm: '', expandedPaths: new Set<string>() };
    await settle();
    // Before the fix the spinner waited for a request onMount had decided not to send.
    expect(sentRequest('view:open').path).toBe('/srv/other.md');
    expect(el.querySelector('.loading-state')).not.toBeNull();
  });

  it('does not re-pin a path that was already absolute', async () => {
    const onResolvedPath = vi.fn();
    mountIn(ViewerOverlay as never, {
      filePath: '/srv/notes.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onResolvedPath
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(onResolvedPath).not.toHaveBeenCalled();
  });

  it('opens a Markdown file in the Markdown viewer, reading it by its resolved path', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: 'README.md', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/docs/README.md', exists: true, viewerType: 'text', mimeType: 'text/markdown', correlationId,
      fileUrl: 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fdocs%2FREADME.md&session=owner-sm'
    });
    await settle();
    expect(el.querySelector('iframe')).toBeNull();
    const cache = onCacheChange.mock.calls[0][0];
    expect(cache.resolvedViewer).toBe('markdown');
    expect(cache.fileUrl).toContain('/m/tok/session-file');

    await vi.waitFor(() => expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(true), { timeout: HANG_MS });
    const read = sentRequest('view:readFile');
    expect(read.path).toBe('/srv/docs/README.md');
    expect(read.sessionId).toBe('owner-sm');
  });

  it('a nonexistent relative file still says not found', async () => {
    const onResolvedPath = vi.fn();
    const el = mountIn(ViewerOverlay as never, {
      filePath: 'nope.md', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, onResolvedPath
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: 'nope.md', exists: false, error: 'File not found', correlationId });
    await settle();
    expect(el.querySelector('.error-message')?.textContent).toBe('Not found on buildhub: nope.md');
    expect(onResolvedPath).not.toHaveBeenCalled();
  });

  it('shows the backend error from a correlated reply', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/gone.txt', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/gone.txt', exists: false, error: 'File not found', correlationId });
    await settle();
    expect(el.querySelector('.error-message')?.textContent).toBe('Not found on buildhub: /srv/gone.txt');
  });

  it('a not-found names the host it looked on: this machine for no session, else the recorded host', async () => {
    // The bug this pins: a file opened from a remote folder was read on the window's own machine
    // and said only "File not found", which a missing file says too.
    let el = mountIn(ViewerOverlay as never, {
      filePath: '/home/u/shot.png', sessionId: null, cache: null, onCacheChange, onClose
    });
    await settle();
    let { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/home/u/shot.png', exists: false, error: 'File not found', correlationId });
    await settle();
    expect(el.querySelector('[data-testid="viewer-error"]')?.textContent).toBe('Not found on tablet: /home/u/shot.png');
    destroy(); host.remove(); mockSend.mockReset();

    el = mountIn(ViewerOverlay as never, {
      filePath: '/home/u/shot.png', sessionId: 'not-live', host: { kind: 'workspace', uri: 'workspace://me@buildhub' },
      cache: null, onCacheChange, onClose
    });
    await settle();
    ({ correlationId } = sentRequest('view:open'));
    deliver('view:info', { path: '/home/u/shot.png', exists: false, error: 'Permission denied', correlationId });
    await settle();
    expect(el.querySelector('[data-testid="viewer-error"]')?.textContent).toBe('Permission denied (on buildhub (recorded))');
  });
});

/**
 * "View shows an empty screen": text types Chromium will not render (TypeScript, C#, CSV, files
 * with no extension) were pointed at a sandboxed frame, which tried to DOWNLOAD them — blocked by
 * the sandbox, leaving a blank pane. A binary closed itself the moment it opened.
 */
describe('ViewerOverlay content (mounted)', () => {
  const onClose = vi.fn();
  const onCacheChange = vi.fn();
  beforeEach(() => { onClose.mockReset(); onCacheChange.mockReset(); });

  async function open(path: string, info: Record<string, unknown>, extra: Record<string, unknown> = {}) {
    const el = mountIn(ViewerOverlay as never, { filePath: path, sessionId: 'owner-sm', cache: null, onCacheChange, onClose, ...extra });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path, exists: true, correlationId, ...info });
    await settle();
    return el;
  }

  it('draws a source file as numbered lines read through its owner session', async () => {
    const el = await open('/srv/c.cs', { viewerType: 'text', mimeType: 'text/x-csharp', size: 30 });
    expect(el.querySelector('iframe')).toBeNull();
    await vi.waitFor(() => expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(true), { timeout: HANG_MS });
    const read = sentRequest('view:readFile');
    expect(read.sessionId).toBe('owner-sm');
    deliver('view:fileContent', { path: '/srv/c.cs', content: 'class A {}\nclass B {}', correlationId: read.correlationId });
    await settle();
    const lines = [...el.querySelectorAll('.ln .tx')].map((n) => n.textContent);
    expect(lines).toEqual(['class A {}', 'class B {}']);
    expect(el.querySelector('.ln .no')?.textContent).toBe('1');
  });

  it('says when a file was cut short', async () => {
    const el = await open('/srv/big.log', { viewerType: 'text', mimeType: 'text/plain' });
    await vi.waitFor(() => expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(true), { timeout: HANG_MS });
    const read = sentRequest('view:readFile');
    deliver('view:fileContent', { path: '/srv/big.log', content: 'x', truncated: true, totalSize: 9_000_000, correlationId: read.correlationId });
    await settle();
    expect(el.querySelector('.notice')?.textContent).toMatch(/first/i);
  });

  it('offers Edit, which hands the resolved path to the editor', async () => {
    const onEdit = vi.fn();
    const el = await open('/srv/c.cs', { viewerType: 'text', mimeType: 'text/x-csharp' }, { onEdit });
    const edit = [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent === 'Edit')!;
    edit.click();
    expect(onEdit).toHaveBeenCalledWith('/srv/c.cs');
  });

  it('a binary stays open on a details panel instead of closing itself', async () => {
    const el = await open('/srv/app.exe', { viewerType: 'binary', mimeType: 'application/octet-stream', size: 2048 });
    expect(onClose).not.toHaveBeenCalled();
    const panel = el.querySelector('[data-testid="binary-panel"]')!;
    expect(panel).not.toBeNull();
    expect(panel.textContent).toContain('/srv/app.exe');
    expect(panel.textContent).toContain('application/octet-stream');
  });

  it('"Open in default app" asks the owner session and shows a failure', async () => {
    const el = await open('/srv/app.exe', { viewerType: 'binary', mimeType: 'application/octet-stream' });
    [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent === 'Open in default app')!.click();
    await settle();
    const req = sentRequest('view:openExternal');
    expect(req).toMatchObject({ path: '/srv/app.exe', sessionId: 'owner-sm' });
    deliver('view:openExternal:result', { path: '/srv/app.exe', success: false, error: 'No application is associated' });
    await settle();
    expect(el.querySelector('[data-testid="binary-panel"]')?.textContent).toContain('No application is associated');
  });

  it('"Show as text" reads the binary in the text viewer', async () => {
    const el = await open('/srv/blob.dat', { viewerType: 'binary', mimeType: 'application/octet-stream' });
    [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.textContent === 'Show as text')!.click();
    await settle();
    expect(el.querySelector('[data-testid="text-viewer"]')).not.toBeNull();
    await vi.waitFor(() => expect(sentRequest('view:readFile').path).toBe('/srv/blob.dat'), { timeout: HANG_MS });
  });

  it('an image is drawn by the app, fitted to the pane, from the file server', async () => {
    const el = await open('/srv/e.png', {
      viewerType: 'image', mimeType: 'image/png',
      fileUrl: 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fe.png&session=owner-sm'
    });
    expect(el.querySelector('iframe')).toBeNull();
    const media = el.querySelector('[data-testid="media-viewer"]')!;
    expect(media.getAttribute('data-kind')).toBe('image');
    expect(media.querySelector('img')!.getAttribute('src')).toContain('/m/tok/session-file');
  });
});

describe('TreeViewer (mounted)', () => {
  it('reads through its owner session and aborts on destroy', async () => {
    const onCacheChange = vi.fn();
    mountIn(TreeViewer as never, {
      filePath: '/srv/data.json', sessionId: 'owner-sm', cache: null, onCacheChange
    });
    await settle();
    const req = sentRequest('view:readFile');
    expect(req.sessionId).toBe('owner-sm');
    expect(req.correlationId).toBeTruthy();
    expect([...handlers.values()].some((s) => s.size > 0)).toBe(true);

    destroy();
    await settle();
    expect([...handlers.values()].every((s) => s.size === 0)).toBe(true);

    deliver('view:fileContent', { path: '/srv/data.json', content: '{}', correlationId: req.correlationId });
    await settle();
    expect(onCacheChange).not.toHaveBeenCalled();
  });

  it('ignores a content reply for the same path with another correlation id', async () => {
    const el = mountIn(TreeViewer as never, {
      filePath: '/srv/data.json', sessionId: 'owner-sm', cache: null, onCacheChange: vi.fn()
    });
    await settle();
    const req = sentRequest('view:readFile');
    deliver('view:fileContent', { path: '/srv/data.json', content: '{"a":1}', correlationId: 'other' });
    await settle();
    expect(el.textContent).not.toContain('"a"');

    deliver('view:fileContent', { path: '/srv/data.json', content: '{"a":1}', correlationId: req.correlationId });
    await settle();
    expect(el.textContent).toContain('a');
  });
});

/**
 * A viewer shown as a pane beside the terminal (a `viewer` desktop process): the user keeps typing
 * to the terminal while a video plays, so Escape is not the panel's, a click beside it closes
 * nothing, and Close ends the panel.
 */
describe('ViewerOverlay as a panel', () => {
  const onClose = vi.fn();
  const onCacheChange = vi.fn();
  beforeEach(() => { onClose.mockReset(); onCacheChange.mockReset(); });

  async function openVideo(props: Record<string, unknown>) {
    const el = mountIn(ViewerOverlay as never, {
      filePath: 'clips/take1.mp4', sessionId: 'owner-sm', cache: null, onCacheChange, onClose, ...props
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', {
      path: '/srv/clips/take1.mp4', exists: true, viewerType: 'media', mimeType: 'video/mp4', correlationId,
      fileUrl: 'http://127.0.0.1:5555/m/tok/session-file?path=%2Fsrv%2Fclips%2Ftake1.mp4&session=owner-sm'
    });
    await settle();
    return el;
  }

  it('plays the video with no scrim, and leaves Escape and a click beside it to the terminal', async () => {
    const el = await openVideo({ panel: true });
    const root = el.querySelector('[data-testid="viewer-panel"]') as HTMLElement;
    expect(root).not.toBeNull();
    expect(root.querySelector('video')).not.toBeNull();
    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
    root.click();
    expect(onClose).not.toHaveBeenCalled();
  });

  it('pins its row to the path the host resolved, and offers no "Open in panel" of itself', async () => {
    const onResolvedPath = vi.fn();
    const onPanel = vi.fn();
    const el = await openVideo({ panel: true, onResolvedPath, onPanel });
    expect(onResolvedPath).toHaveBeenCalledWith('/srv/clips/take1.mp4');
    expect(el.querySelector('[data-testid="viewer-to-panel"]')).toBeNull();
  });

  it('the overlay offers "Open in panel", handing over the resolved path', async () => {
    const onPanel = vi.fn();
    const el = await openVideo({ onPanel });
    (el.querySelector('[data-testid="viewer-to-panel"]') as HTMLButtonElement).click();
    expect(onPanel).toHaveBeenCalledWith('/srv/clips/take1.mp4');
  });

  it('"Open in panel" carries on from the moment the overlay was playing, instead of starting over', async () => {
    const onPanel = vi.fn();
    let el = await openVideo({ onPanel });
    const overlayVideo = el.querySelector('video') as HTMLVideoElement;
    Object.defineProperty(overlayVideo, 'currentTime', { value: 83.7, configurable: true, writable: true });
    Object.defineProperty(overlayVideo, 'paused', { value: false, configurable: true });
    (el.querySelector('[data-testid="viewer-to-panel"]') as HTMLButtonElement).click();
    expect(onPanel).toHaveBeenCalledWith('/srv/clips/take1.mp4');
    // The overlay goes; the panel loads the file afresh in its own player.
    destroy();
    host.remove();
    mockSend.mockReset();
    el = await openVideo({ panel: true });
    const panelVideo = el.querySelector('video') as HTMLVideoElement;
    let seekedTo: number | undefined;
    Object.defineProperty(panelVideo, 'currentTime', { configurable: true, get: () => seekedTo ?? 0, set: (v: number) => { seekedTo = v; } });
    const play = vi.fn().mockResolvedValue(undefined);
    panelVideo.play = play;
    panelVideo.dispatchEvent(new Event('loadedmetadata'));
    expect(seekedTo).toBe(83.7);
    expect(play).toHaveBeenCalledTimes(1);
  });

  it('a paused video handed to a panel lands on the same moment, still paused; the next viewer of it starts over', async () => {
    let el = await openVideo({ onPanel: vi.fn() });
    const overlayVideo = el.querySelector('video') as HTMLVideoElement;
    Object.defineProperty(overlayVideo, 'currentTime', { value: 12, configurable: true, writable: true });
    Object.defineProperty(overlayVideo, 'paused', { value: true, configurable: true });
    (el.querySelector('[data-testid="viewer-to-panel"]') as HTMLButtonElement).click();
    destroy(); host.remove(); mockSend.mockReset();

    el = await openVideo({ panel: true });
    let video = el.querySelector('video') as HTMLVideoElement;
    let seekedTo: number | undefined;
    Object.defineProperty(video, 'currentTime', { configurable: true, get: () => seekedTo ?? 0, set: (v: number) => { seekedTo = v; } });
    const play = vi.fn().mockResolvedValue(undefined);
    video.play = play;
    video.dispatchEvent(new Event('loadedmetadata'));
    expect(seekedTo).toBe(12);
    expect(play).not.toHaveBeenCalled();

    // Taken once: another viewer of the same file is not resumed from it.
    destroy(); host.remove(); mockSend.mockReset();
    el = await openVideo({ panel: true });
    video = el.querySelector('video') as HTMLVideoElement;
    seekedTo = undefined;
    Object.defineProperty(video, 'currentTime', { configurable: true, get: () => seekedTo ?? 0, set: (v: number) => { seekedTo = v; } });
    video.dispatchEvent(new Event('loadedmetadata'));
    expect(seekedTo).toBeUndefined();
  });

  it('"Copy time" copies the file name and the moment playing, never typing it anywhere', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const el = await openVideo({ panel: true });
    const video = el.querySelector('video') as HTMLVideoElement;
    Object.defineProperty(video, 'currentTime', { value: 83.7, configurable: true });
    (el.querySelector('[data-testid="media-copy-time"]') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(writeText).toHaveBeenCalledWith('take1.mp4 @ 1:23'), { timeout: HANG_MS });
    expect(mockSend.mock.calls.some((c) => String(c[0]).startsWith('pty:') || String(c[0]).startsWith('process:'))).toBe(false);
  });
});
