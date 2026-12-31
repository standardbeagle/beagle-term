import { describe, expect, it } from 'vitest';
import {
  conflictFromReply, describeEncoding, diffLines, identityFromPayload, identityPayload,
  restoredDraftConflict, type EditorFileIdentity
} from './editor-file';

describe('restoredDraftConflict — may a draft kept from before be saved over what is on disk now?', () => {
  it('answers nothing when the host reports no versions: there is no evidence either way', () => {
    expect(restoredDraftConflict(null, null)).toBeNull();
    expect(restoredDraftConflict('sha256:a', null)).toBeNull();
  });

  it('lets a draft through when the file is still the version it was made on', () => {
    expect(restoredDraftConflict('sha256:a', 'sha256:a')).toBeNull();
  });

  it('reports a file changed while away (an agent, another editor, a disconnect)', () => {
    expect(restoredDraftConflict('sha256:a', 'sha256:b')).toEqual({ reason: 'modified', currentVersion: 'sha256:b' });
  });

  it('reports a file deleted or moved while away', () => {
    expect(restoredDraftConflict('sha256:a', 'absent')).toEqual({ reason: 'deleted', currentVersion: 'absent' });
  });

  it('reports a new file that someone else created meanwhile', () => {
    expect(restoredDraftConflict('absent', 'sha256:b')).toEqual({ reason: 'exists', currentVersion: 'sha256:b' });
  });

  it('holds a legacy draft (no baseline) over an existing file for an explicit choice', () => {
    expect(restoredDraftConflict(null, 'sha256:b')).toEqual({ reason: 'unverified', currentVersion: 'sha256:b' });
    // Nothing to overwrite: saving it creates the file.
    expect(restoredDraftConflict(null, 'absent')).toBeNull();
  });
});

describe('conflictFromReply', () => {
  it('reads the typed conflict and ignores a success', () => {
    expect(conflictFromReply({ conflict: { reason: 'deleted', currentVersion: 'absent' } }))
      .toEqual({ reason: 'deleted', currentVersion: 'absent' });
    expect(conflictFromReply({ conflict: { reason: 'exists', currentVersion: null } }))
      .toEqual({ reason: 'exists', currentVersion: null });
    expect(conflictFromReply({ success: true, version: 'sha256:x' })).toBeNull();
  });

  it('treats an unknown reason as a modification, never as a success', () => {
    expect(conflictFromReply({ conflict: { reason: 'something-new' } })?.reason).toBe('modified');
  });
});

describe('describeEncoding', () => {
  it.each([
    ['utf-8', 'lf', false, 'UTF-8 · LF'],
    ['utf-8-bom', 'crlf', false, 'UTF-8 with BOM · CRLF'],
    ['utf-16le', 'crlf', false, 'UTF-16 LE · CRLF'],
    ['utf-16be', 'lf', false, 'UTF-16 BE · LF'],
    ['utf-8', 'crlf', true, 'UTF-8 · mixed line endings (saves as CRLF)']
  ])('%s/%s mixed=%s → %s', (encoding, newline, mixed, label) => {
    expect(describeEncoding(encoding, newline, mixed)).toBe(label);
  });

  it('says nothing when an older backend reported nothing', () => {
    expect(describeEncoding(null, null)).toBeNull();
  });
});

describe('diffLines', () => {
  it('marks the lines only on disk and only in the draft, keeping the common ones', () => {
    const lines = diffLines('a\nb\nc\nd', 'a\nB\nc\nd\ne');
    expect(lines).toEqual([
      { kind: 'same', text: 'a' },
      { kind: 'disk', text: 'b' },
      { kind: 'draft', text: 'B' },
      { kind: 'same', text: 'c' },
      { kind: 'same', text: 'd' },
      { kind: 'draft', text: 'e' }
    ]);
  });

  it('compares a CRLF disk copy with the LF buffer CodeMirror holds as equal', () => {
    expect(diffLines('a\r\nb\r\n', 'a\nb\n')!.every((l) => l.kind === 'same')).toBe(true);
  });

  it('declines a middle too large to diff cheaply rather than allocate for it', () => {
    const big = (tag: string) => Array.from({ length: 1500 }, (_, i) => `${tag}${i}`).join('\n');
    expect(diffLines(big('x'), big('y'))).toBeNull();
  });

  it('finds a few changes however far apart they are', () => {
    const disk = Array.from({ length: 5000 }, (_, i) => `line ${i % 7}`);
    const draft = [...disk];
    draft[1] = 'one';
    draft.splice(2500, 1);
    draft.splice(4000, 0, 'new', 'newer');
    const found = diffLines(disk.join('\n'), draft.join('\n'))!;
    expect(found.filter((l) => l.kind !== 'draft').map((l) => l.text)).toEqual(disk);
    expect(found.filter((l) => l.kind !== 'disk').map((l) => l.text)).toEqual(draft);
    expect(found.filter((l) => l.kind !== 'same')).toHaveLength(5);
  });
});

describe('identity payload', () => {
  const identity: EditorFileIdentity = {
    resolvedPath: '/home/u/a/same.txt', hostKey: 'local', baseVersion: 'sha256:aa',
    textEncoding: 'utf-16be', newline: 'crlf', mixedNewlines: true
  };

  it('round-trips through the attachment payload', () => {
    expect(identityFromPayload({ path: 'same.txt', ...identityPayload(identity), draft: 'x' })).toEqual(identity);
    expect(identityFromPayload(identityPayload({ ...identity, savedAs: true }))).toEqual({ ...identity, savedAs: true });
  });

  it('is absent for a legacy record and contributes nothing when there is no pin', () => {
    expect(identityFromPayload({ path: 'same.txt', draft: 'x' })).toBeUndefined();
    expect(identityFromPayload(null)).toBeUndefined();
    expect(identityPayload(null)).toEqual({});
  });
});
