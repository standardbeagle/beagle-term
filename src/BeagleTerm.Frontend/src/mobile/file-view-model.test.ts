import { describe, expect, it } from 'vitest';
import { canEdit, EDIT_MAX_BYTES, imageTypeOf, isBinary, sortEntries, truncationNote, type FileReadResult } from './file-view-model';
import { dropDraft, draftsFor, keepDraft, loadDrafts, MAX_DRAFTS } from './file-drafts';

const whole: FileReadResult = {
  path: '/w/a.ts', content: 'x', size: 1, truncated: false, version: 'sha256:1', textEncoding: 'utf-8', newline: 'lf',
  editable: true, unsupportedReason: null
};
const all = ['observe', 'respond', 'files', 'terminal'];

describe('file view model', () => {
  it('orders folders first, then by name as people read it', () => {
    const e = (name: string, kind: 'dir' | 'file' = 'file') => ({ name, path: `/w/${name}`, kind, size: 0 });
    expect(sortEntries([e('b10'), e('B2'), e('zdir', 'dir'), e('a1'), e('Adir', 'dir')]).map((x) => x.name))
      .toEqual(['Adir', 'zdir', 'a1', 'B2', 'b10']);
  });

  it('never cuts silently: a cut preview names what is shown and the whole', () => {
    expect(truncationNote({ truncated: false, size: 10 })).toBeNull();
    expect(truncationNote({ truncated: true, size: 3 * 1024 * 1024 }, 512 * 1024)).toBe('Showing the first 512.0 KB of 3.0 MB. The rest is not shown here.');
  });

  it('knows the images it shows inline', () => {
    expect(imageTypeOf('shot.PNG')).toBe('image/png');
    expect(imageTypeOf('logo.svg')).toBeNull(); // its text: an SVG cannot be decoded to pixels
    expect(imageTypeOf('notes.md')).toBeNull();
    expect(imageTypeOf('.png')).toBeNull();
  });

  it('a binary file is the host’s call', () => {
    expect(isBinary({ unsupportedReason: 'This file looks binary (it contains NUL bytes), so …' })).toBe(true);
    expect(isBinary({ unsupportedReason: 'This file is not valid UTF-8 …' })).toBe(false);
    expect(isBinary({ unsupportedReason: null })).toBe(false);
  });

  it('edits only a whole, versioned text file within the phone’s size, with Full terminal', () => {
    expect(canEdit(whole, all)).toEqual({ ok: true });
    expect(canEdit(whole, ['files'])).toMatchObject({ ok: false, reason: 'scope' });
    expect(canEdit({ ...whole, truncated: true }, all)).toMatchObject({ ok: false, reason: 'truncated' });
    expect(canEdit({ ...whole, size: EDIT_MAX_BYTES + 1 }, all)).toMatchObject({ ok: false, reason: 'too-large' });
    expect(canEdit({ ...whole, editable: false, unsupportedReason: 'UTF-32' }, all)).toMatchObject({ ok: false, reason: 'unsupported', text: 'UTF-32' });
    expect(canEdit({ ...whole, version: null }, all)).toMatchObject({ ok: false, reason: 'unversioned' });
  });
});

describe('file drafts', () => {
  const store = () => {
    const m = new Map<string, string>();
    return { getItem: (k: string) => m.get(k) ?? null, setItem: (k: string, v: string) => void m.set(k, v) };
  };
  const draft = (path: string, at: number, host = 'h') => ({ host, path, content: 'c', baseVersion: 'v', textEncoding: null, newline: null, at });

  it('keeps one per file, per host, newest first', () => {
    const s = store();
    keepDraft(draft('/a', 1), s);
    keepDraft(draft('/b', 2), s);
    keepDraft({ ...draft('/a', 3), content: 'newer' }, s);
    keepDraft(draft('/a', 4, 'other'), s);
    expect(draftsFor('h', s).map((d) => [d.path, d.content])).toEqual([['/a', 'newer'], ['/b', 'c']]);
    dropDraft('h', '/a', s);
    expect(draftsFor('h', s).map((d) => d.path)).toEqual(['/b']);
  });

  it('is bounded: the oldest goes, and a draft too large to edit here is not kept', () => {
    const s = store();
    for (let i = 0; i < MAX_DRAFTS + 5; i++) keepDraft(draft(`/f${i}`, i), s);
    const kept = loadDrafts(s);
    expect(kept).toHaveLength(MAX_DRAFTS);
    expect(kept.some((d) => d.path === '/f0')).toBe(false);
    expect(keepDraft({ ...draft('/huge', 99), content: 'x'.repeat(EDIT_MAX_BYTES + 1) }, s)).toBe(false);
  });

  it('survives storage that is broken or full', () => {
    expect(loadDrafts({ getItem: () => '{not json', setItem: () => {} })).toEqual([]);
    expect(keepDraft(draft('/a', 1), { getItem: () => null, setItem: () => { throw new Error('QuotaExceededError'); } })).toBe(false);
  });
});
