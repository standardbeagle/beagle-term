import { describe, expect, it, vi } from 'vitest';
import { createFileBrowser } from './file-browser.svelte';
import { findDraft, keepDraft } from './file-drafts';
import { TransferError } from '$lib/utils/host-file-transfer';
import type { MobileTransport } from './transport';

/**
 * A host as the daemon behaves: `file.read` versions content, `file.write` replaces the file only when the caller
 * names the version that is on disk, and answers a conflict (no `success`) otherwise. Unconditional when no version is
 * named — which is exactly why the phone must always name one.
 */
function host(files: Record<string, string>) {
  const disk = new Map(Object.entries(files));
  const versions = new Map<string, number>([...disk.keys()].map((k) => [k, 1]));
  const version = (p: string) => (disk.has(p) ? `sha256:${p}#${versions.get(p)}` : 'absent');
  const change = (p: string, text: string) => {
    disk.set(p, text);
    versions.set(p, (versions.get(p) ?? 0) + 1);
  };
  const calls: Array<{ method: string; payload: Record<string, unknown> }> = [];
  const fail = (message: string, code: string) => ({ ok: false, error: { message, code: 'backend', payload: { code } } });
  const t = {
    request: vi.fn(async (method: string, payload: Record<string, unknown> = {}) => {
      calls.push({ method, payload });
      const path = String(payload.path ?? '');
      switch (method) {
        case 'files:locate': {
          // The terminal stands in /w; a printed path is relative to it.
          if (!payload.path) return { ok: true, value: { path: '/w', exists: true } };
          const abs = String(payload.path).startsWith('/') ? String(payload.path) : `/w/${payload.path}`;
          const exists = disk.has(abs) || [...disk.keys()].some((k) => k.startsWith(abs + '/'));
          return { ok: true, value: { path: abs, exists } };
        }
        case 'files:download': {
          const text = disk.get(path) ?? '';
          return { ok: true, value: { path, name: path.split('/').pop(), mimeType: 'image/png', offset: 0, size: text.length, totalSize: text.length, data: btoa(text) } };
        }
        case 'files:list':
          return {
            ok: true,
            value: {
              path,
              entries: [...disk.keys()]
                .filter((k) => k.startsWith(path + '/') && !k.slice(path.length + 1).includes('/'))
                .map((k) => ({ name: k.slice(path.length + 1), path: k, kind: 'file', size: disk.get(k)!.length }))
                .concat(path === '/w' ? [{ name: 'src', path: '/w/src', kind: 'dir', size: 0 }] : []),
              truncated: false
            }
          };
        case 'files:read': {
          if (!disk.has(path)) return fail(`File not found: ${path}`, 'not-found');
          const text = disk.get(path)!;
          const max = Number(payload.maxBytes ?? Infinity);
          const truncated = text.length > max;
          const binary = text.includes('\0');
          return {
            ok: true,
            value: {
              path, content: truncated ? text.slice(0, max) : text, size: text.length, truncated,
              version: truncated ? null : version(path), textEncoding: 'utf-8', newline: 'lf',
              editable: !truncated && !binary,
              unsupportedReason: binary ? 'This file looks binary (it contains NUL bytes), so it is shown read-only and cannot be saved from the editor' : null
            }
          };
        }
        case 'files:write': {
          if (payload.expectedVersion !== undefined && payload.expectedVersion !== version(path)) {
            return { ok: true, value: { path, conflict: { reason: 'modified', currentVersion: version(path) } } };
          }
          change(path, String(payload.content));
          return { ok: true, value: { path, success: true, version: version(path) } };
        }
      }
      return fail('unknown', 'bad-request');
    })
  } as unknown as MobileTransport;
  return { t, calls, disk, change };
}

function memoryStore(): Pick<Storage, 'getItem' | 'setItem'> {
  const m = new Map<string, string>();
  return { getItem: (k) => m.get(k) ?? null, setItem: (k, v) => void m.set(k, v) };
}

const target = () => ({ processId: 'p1', sessionManagerId: 'host:me@box:22' });
const editor = ['observe', 'respond', 'files', 'terminal'];

describe('phone file browser', () => {
  it('opens where the terminal stands, folders first, on the terminal’s host', async () => {
    const h = host({ '/w/b.txt': 'b', '/w/a.txt': 'a' });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.start();
    expect(fb.dir?.path).toBe('/w');
    expect(fb.dir?.entries.map((e) => e.name)).toEqual(['src', 'a.txt', 'b.txt']);
    expect(h.calls[0]).toMatchObject({ method: 'files:locate', payload: { processId: 'p1', sessionManagerId: 'host:me@box:22' } });
    expect(h.calls.every((c) => c.payload.sessionManagerId === 'host:me@box:22')).toBe(true);
  });

  it('a large file opens cut on the host, and says how much of how much is shown', async () => {
    const h = host({ '/w/big.log': 'x'.repeat(2 * 1024 * 1024) });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.openPath('/w/big.log');
    expect(h.calls.at(-1)?.payload.maxBytes).toBe(512 * 1024);
    expect(fb.file?.kind).toBe('text');
    if (fb.file?.kind !== 'text') return;
    expect(fb.file.read.content.length).toBe(512 * 1024);
    expect(fb.file.note).toBe('Showing the first 512.0 KB of 2.0 MB. The rest is not shown here.');
    // A cut preview is never something to save back.
    expect(fb.beginEdit()).toBe(false);
    expect(fb.editRefusal).toContain('Only part of this file');
  });

  it('a binary file says so, in the host’s words', async () => {
    const h = host({ '/w/a.out': 'ELF\0\0\0' });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.openPath('/w/a.out');
    expect(fb.file).toMatchObject({ kind: 'binary', reason: expect.stringContaining('binary') });
  });

  it('a missing file is an error, not an empty one', async () => {
    const h = host({});
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.openPath('/w/gone.txt');
    expect(fb.file).toMatchObject({ kind: 'error', text: 'There is no such file on that computer.' });
  });

  it('edits and saves against the version that was read', async () => {
    const h = host({ '/w/notes.md': 'one\n' });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.openPath('/w/notes.md');
    expect(fb.beginEdit()).toBe(true);
    fb.setDraft('one\ntwo\n');
    expect(fb.dirty).toBe(true);
    expect(await fb.save()).toBe(true);
    expect(h.disk.get('/w/notes.md')).toBe('one\ntwo\n');
    const write = h.calls.find((c) => c.method === 'files:write')!;
    expect(write.payload).toMatchObject({ expectedVersion: 'sha256:/w/notes.md#1', textEncoding: 'utf-8', newline: 'lf' });
    expect(fb.edit?.status).toEqual({ kind: 'saved', text: 'Saved.' });
    expect(fb.dirty).toBe(false);

    // A second save is based on what the first one wrote, not on the original read.
    fb.setDraft('one\ntwo\nthree\n');
    expect(await fb.save()).toBe(true);
    expect(h.disk.get('/w/notes.md')).toBe('one\ntwo\nthree\n');
  });

  it('REFUSES a save when the file changed on disk since it was opened, keeps the draft, and offers reload', async () => {
    const h = host({ '/w/notes.md': 'one\n' });
    const drafts = memoryStore();
    const fb = createFileBrowser(h.t, target, () => editor, { drafts });
    await fb.openPath('/w/notes.md');
    fb.beginEdit();
    fb.setDraft('mine\n');
    h.change('/w/notes.md', 'someone else\n');

    expect(await fb.save()).toBe(false);

    // Nothing was written over the other change.
    expect(h.disk.get('/w/notes.md')).toBe('someone else\n');
    expect(fb.edit?.conflict).toEqual({ reason: 'modified', currentVersion: 'sha256:/w/notes.md#2' });
    expect(fb.edit?.status?.text).toBe('This file changed on disk since you opened it. Your changes have not been saved.');
    expect(fb.edit?.draft).toBe('mine\n');
    expect(findDraft('host:me@box:22', '/w/notes.md', drafts)?.content).toBe('mine\n');

    // A second try is refused here too: the draft is still based on the old version.
    expect(await fb.save()).toBe(false);
    expect(h.calls.filter((c) => c.method === 'files:write')).toHaveLength(1);

    // Reload: the file as it is now, the draft gone.
    await fb.reload();
    expect(fb.edit).toBeNull();
    expect(fb.file?.kind === 'text' && fb.file.read.content).toBe('someone else\n');
    expect(findDraft('host:me@box:22', '/w/notes.md', drafts)).toBeNull();
  });

  it('keeps an unsaved draft across a reload, and checks it against the disk before any save', async () => {
    const h = host({ '/w/notes.md': 'one\n' });
    const drafts = memoryStore();
    const first = createFileBrowser(h.t, target, () => editor, { drafts, draftDelayMs: 0 });
    await first.openPath('/w/notes.md');
    first.beginEdit();
    first.setDraft('one\ndraft\n');
    first.stop(); // the page goes away

    // The page comes back: the draft is listed, and reopening the file puts it back in the editor.
    const again = createFileBrowser(h.t, target, () => editor, { drafts });
    expect(again.drafts.map((d) => d.path)).toEqual(['/w/notes.md']);
    await again.openPath('/w/notes.md');
    expect(again.edit?.draft).toBe('one\ndraft\n');
    expect(again.edit?.conflict).toBeNull();
    expect(await again.save()).toBe(true);
    expect(h.disk.get('/w/notes.md')).toBe('one\ndraft\n');
    expect(again.drafts).toEqual([]);

    // A draft whose file changed while the page was away opens as a conflict, and saves nothing.
    keepDraft({ host: 'host:me@box:22', path: '/w/notes.md', content: 'stale\n', baseVersion: 'sha256:/w/notes.md#1', textEncoding: 'utf-8', newline: 'lf', at: 1 }, drafts);
    const third = createFileBrowser(h.t, target, () => editor, { drafts });
    await third.openPath('/w/notes.md');
    expect(third.edit?.conflict?.reason).toBe('modified');
    expect(await third.save()).toBe(false);
    expect(h.disk.get('/w/notes.md')).toBe('one\ndraft\n');
  });

  it('closing keeps unsaved changes without asking; only changes that cannot be kept are named', async () => {
    const h = host({ '/w/notes.md': 'one\n' });
    const drafts = memoryStore();
    const fb = createFileBrowser(h.t, target, () => editor, { drafts });
    await fb.openPath('/w/notes.md');
    expect(fb.keepForClose()).toBeNull(); // nothing edited
    fb.beginEdit();
    fb.setDraft('two\n');
    expect(fb.keepForClose()).toBeNull();
    expect(findDraft('host:me@box:22', '/w/notes.md', drafts)?.content).toBe('two\n');

    // Storage that refuses: the close must say which file's changes would go.
    const full = createFileBrowser(h.t, target, () => editor, { drafts: { getItem: () => null, setItem: () => { throw new Error('QuotaExceededError'); } } });
    await full.openPath('/w/notes.md');
    full.beginEdit();
    full.setDraft('three\n');
    expect(full.keepForClose()).toBe('notes.md');
  });

  /** Save, then straight back to the folder: the save is still on its way over a phone's link. */
  async function saveThenBack(gate: { when: 'write' | 'reply' }) {
    const h = host({ '/w/a.txt': 'one' });
    let release!: () => void;
    const held = new Promise<void>((r) => { release = r; });
    const answer = h.t.request as unknown as (m: string, p?: Record<string, unknown>) => Promise<unknown>;
    const t = {
      request: async (method: string, payload?: Record<string, unknown>) => {
        if (method === 'files:write' && gate.when === 'write') await held;
        const reply = await answer(method, payload);
        if (method === 'files:write' && gate.when === 'reply') await held;
        return reply;
      }
    } as unknown as MobileTransport;
    const store = memoryStore();
    const fb = createFileBrowser(t, target, () => editor, { drafts: store });
    await fb.openPath('/w/a.txt');
    fb.beginEdit();
    fb.setDraft('two');
    const saving = fb.save();
    await Promise.resolve();
    fb.closeFile();
    return { h, fb, store, release, saving };
  }

  it('a save that lands after the file was closed leaves no draft, and no conflict with itself', async () => {
    const { h, fb, store, release, saving } = await saveThenBack({ when: 'write' });
    expect(fb.drafts).toHaveLength(1);           // not known to be saved yet
    release();
    await saving;
    expect(fb.drafts).toEqual([]);
    expect(findDraft('host:me@box:22', '/w/a.txt', store)).toBeNull();
    await fb.openPath('/w/a.txt');
    expect(fb.file).toMatchObject({ read: { content: 'two' } });
    expect(fb.edit).toBeNull();
    // A later save is checked against what is on disk, as ever.
    expect(h.calls.filter((c) => c.method === 'files:write')).toHaveLength(1);
  });

  it('a file opened again while its save is answered shows what was saved, not a conflict', async () => {
    const { fb, release, saving } = await saveThenBack({ when: 'reply' });
    await fb.openPath('/w/a.txt');               // the save is on disk, its answer is not here
    expect(fb.edit).toBeNull();
    expect(fb.drafts).toEqual([]);
    release();
    await saving;
    expect(fb.file).toMatchObject({ read: { content: 'two' } });
  });

  it('a file opened again before its save landed is edited on from it', async () => {
    const { h, fb, release, saving } = await saveThenBack({ when: 'write' });
    await fb.openPath('/w/a.txt');               // the draft, over what is still on disk
    expect(fb.edit?.draft).toBe('two');
    fb.setDraft('two and more');
    release();
    await saving;
    expect(await fb.save()).toBe(true);          // its own first save is no conflict
    expect(h.calls.at(-1)?.payload).toMatchObject({ content: 'two and more' });
  });

  it('editing needs Full terminal, and says how to get it', async () => {
    const h = host({ '/w/notes.md': 'one\n' });
    const fb = createFileBrowser(h.t, target, () => ['observe', 'respond', 'files'], { drafts: memoryStore() });
    await fb.openPath('/w/notes.md');
    expect(fb.beginEdit()).toBe(false);
    expect(fb.editRefusal).toContain('Full terminal');
  });

  function showing(files: Record<string, string>, showFile: MobileTransport['showFile']) {
    const h = host(files);
    return createFileBrowser({ ...h.t, showFile } as MobileTransport, target, () => editor, { drafts: memoryStore() });
  }

  it('shows a page from the web host’s address, offers its text, and closes it when it is left', async () => {
    const close = vi.fn();
    const showFile = vi.fn(async () => ({ as: 'page' as const, url: '/api/files/view/file/x', name: 'a.html', size: 5, close }));
    const fb = showing({ '/w/a.html': '<p>hi' }, showFile);
    await fb.openPath('/w/a.html');
    expect(showFile).toHaveBeenCalledWith({ path: '/w/a.html', sessionManagerId: 'host:me@box:22' });
    expect(fb.file).toMatchObject({ kind: 'shown', asText: true });
    await fb.showText();
    expect(close).toHaveBeenCalledOnce();
    expect(fb.file).toMatchObject({ kind: 'text', read: { content: '<p>hi' } });
    // An edit left unsaved is what a file is opened for again.
    fb.beginEdit();
    fb.setDraft('<p>ho');
    fb.closeFile();
    await fb.openPath('/w/a.html');
    expect(fb.edit?.draft).toBe('<p>ho');
    expect(showFile).toHaveBeenCalledOnce();
  });

  it('a picture whose size was not known, and is too large to decode here, is shown by an element', async () => {
    const h = host({});
    const request = vi.fn(async () => ({ ok: true, value: { path: '/w/a.png', data: '', totalSize: 15 * 1024 * 1024 } }));
    const showFile = vi.fn(async () => ({ as: 'image' as const, url: 'u', name: 'a.png', size: 15 * 1024 * 1024, close: vi.fn() }));
    const fb = createFileBrowser({ ...h.t, request, showFile } as unknown as MobileTransport, target, () => editor, { drafts: memoryStore() });
    await fb.openPath('/w/a.png');
    expect(fb.file).toMatchObject({ kind: 'shown', name: 'a.png' });
  });

  it('the text of a page, read from disk again, is still its text', async () => {
    const showFile = vi.fn(async () => ({ as: 'page' as const, url: 'u', name: 'a.html', size: 5, close: vi.fn() }));
    const fb = showing({ '/w/a.html': '<p>hi' }, showFile);
    await fb.openPath('/w/a.html');
    await fb.showText();
    fb.beginEdit();
    fb.setDraft('<p>ho');
    await fb.reload();
    expect(fb.edit).toBeNull();
    expect(fb.file).toMatchObject({ kind: 'text', read: { content: '<p>hi' } });
  });

  it('a file the host does not show is read as text; a refusal is said', async () => {
    const fb = showing({ '/w/a.html': 'text' }, async () => { throw new TransferError('No', 'unsupported'); });
    await fb.openPath('/w/a.html');
    expect(fb.file).toMatchObject({ kind: 'text' });
    const refused = showing({}, async () => { throw new TransferError('Permission denied', 'refused'); });
    await refused.openPath('/w/a.mp4');
    expect(refused.file).toMatchObject({ kind: 'error', text: 'Permission denied' });
  });

  it('a file left before the host had opened it is closed as soon as it has', async () => {
    const close = vi.fn();
    let opened!: () => void;
    const fb = showing({}, () => new Promise((r) => { opened = () => r({ as: 'video', url: 'u', name: 'a.mp4', size: 1, close }); }));
    const opening = fb.openPath('/w/a.mp4');
    fb.closeFile();
    opened();
    await opening;
    expect(close).toHaveBeenCalledOnce();
    expect(fb.file).toBeNull();
  });

  it('shows an image inline, decoded in the page (a blob: image is refused by the web host’s CSP)', async () => {
    const h = host({ '/w/shot.png': 'PNGDATA' });
    const close = vi.fn();
    const decodeImage = vi.fn(async (blob: Blob) => ({ width: 4, height: 3, close, size: blob.size }) as unknown as ImageBitmap);
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore(), decodeImage });
    await fb.openPath('/w/shot.png', 7);
    expect(h.calls.at(-1)?.method).toBe('files:download');
    expect(decodeImage.mock.calls[0][0].type).toBe('image/png');
    expect(fb.file).toMatchObject({ kind: 'image', size: 7 });
    fb.closeFile();
    expect(close).toHaveBeenCalled();
  });

  it('a path the terminal printed is resolved by its host, then opened in its folder', async () => {
    const h = host({ '/w/src/app.ts': 'export {}\n' });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.openPrinted('src/app.ts');
    expect(h.calls[0]).toMatchObject({ method: 'files:locate', payload: { processId: 'p1', path: 'src/app.ts' } });
    expect(fb.dir?.path).toBe('/w/src');
    expect(fb.file).toMatchObject({ kind: 'text', path: '/w/src/app.ts' });

    await fb.openPrinted('nope.txt');
    expect(fb.file).toMatchObject({ kind: 'error', text: 'There is no such file on that computer.' });
  });

  it('up goes to the parent folder, and stops at the root', async () => {
    const h = host({ '/w/src/x.ts': 'x' });
    const fb = createFileBrowser(h.t, target, () => editor, { drafts: memoryStore() });
    await fb.list('/w/src');
    await fb.up();
    expect(fb.dir?.path).toBe('/w');
    await fb.list('/');
    const before = h.calls.length;
    await fb.up();
    expect(h.calls.length).toBe(before);
  });
});
