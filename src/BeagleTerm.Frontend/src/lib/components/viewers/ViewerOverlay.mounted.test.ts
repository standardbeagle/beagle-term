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
  discardQueued: () => {}
}));

// The viewer must take its owner from props. If it reaches for the active session instead, this
// poisoned value shows up on the wire.
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { activeSessionId: 'ACTIVE-TAB-SESSION' }
}));

import ViewerOverlay from './ViewerOverlay.svelte';
import TreeViewer from './TreeViewer.svelte';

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
    expect(el.querySelector('iframe')).toBeNull();
    expect(el.querySelector('.loading-state')).not.toBeNull();

    deliver('view:info', { path: '/srv/notes.txt', exists: true, viewerType: 'text', mimeType: 'text/plain', correlationId });
    await settle();
    expect(el.querySelector('iframe')).not.toBeNull();
  });

  it('renders the preview in an empty sandbox pointing at the owner session file', async () => {
    const el = mountIn(ViewerOverlay as never, {
      filePath: '/srv/page.html', sessionId: 'owner-sm', cache: null, onCacheChange, onClose
    });
    await settle();
    const { correlationId } = sentRequest('view:open');
    deliver('view:info', { path: '/srv/page.html', exists: true, viewerType: 'text', mimeType: 'text/html', correlationId });
    await settle();

    const frame = el.querySelector('iframe')!;
    expect(frame.getAttribute('sandbox')).toBe('');
    expect(frame.getAttribute('src')).toContain('session=owner-sm');
    expect(onCacheChange).toHaveBeenCalledTimes(1);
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

    expect(el.querySelector('iframe')!.getAttribute('src')).toBe(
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

    expect(el.querySelector('iframe')!.getAttribute('src')).toContain('/session-file?');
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

    expect(el.querySelector('iframe')!.getAttribute('src')).toContain(encodeURIComponent('/home/me/work/docs/notes.txt'));
    expect(el.querySelector('.file-name')!.getAttribute('title')).toBe('/home/me/work/docs/notes.txt');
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
    expect(el.querySelector('iframe')).not.toBeNull();
    expect(onCacheChange).toHaveBeenCalledWith(expect.objectContaining({ resolvedViewer: 'iframe' }), 7);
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

    await vi.waitFor(() => expect(mockSend.mock.calls.some((c) => c[0] === 'view:readFile')).toBe(true), { timeout: 5000 });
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
    expect(el.querySelector('.error-message')?.textContent).toBe('File not found');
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
    expect(el.querySelector('.error-message')?.textContent).toBe('File not found');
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
