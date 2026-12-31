/**
 * What the file editor knows about the file it is editing, beyond its text.
 *
 * Three production-readiness defects (B03/B04/B09) were the same mistake in three shapes: the
 * editor kept only a path string and the text, so everything else was re-decided at save time —
 * WHICH file (a relative path re-resolved against whatever the session's cwd had become), WHETHER
 * it was still the file that was read (nothing checked), and HOW it was stored (every save wrote
 * UTF-8 with the host's newlines). The daemon now answers all three on `file:read` and they are
 * pinned here, persisted with the draft, and sent back on every save.
 */

/** The file an open editor is bound to. Persisted in the editor attachment's payload. */
export interface EditorFileIdentity {
  /** Absolute path on the session's host, as the daemon resolved it on first read. */
  resolvedPath: string;
  /** Which host that path is on (the owner process's source); a path means nothing elsewhere. */
  hostKey?: string | null;
  /**
   * Version of the disk content the buffer is based on (`sha256:…`, `absent` for a file that
   * did not exist). Null when the host does not report versions (an older daemon).
   */
  baseVersion: string | null;
  /** Encoding a save writes in — the one the file was read in. */
  textEncoding: string | null;
  /** Newline convention a save writes with. */
  newline: string | null;
  mixedNewlines?: boolean;
  /** Saved under another path: `resolvedPath` is the file now, not the one the editor was opened on. */
  savedAs?: boolean;
}

/**
 * What a mounted FileEditor lets code outside it do to its buffer (`window.call editor write|save`
 * from a CLI or an agent). The buffer and the save logic live in the component; this is the only
 * way in, so a remote save runs the very checks a Ctrl+S does (unverified draft, conflict,
 * read-only). Registered with the overlay manager while the editor is mounted.
 */
export interface EditorController {
  /** Replace the whole buffer, unsaved. Refused when it cannot be edited (not loaded, read-only). */
  replace(text: string): { ok: true } | { ok: false; reason: 'busy' | 'refused'; detail: string };
  /** Save as Ctrl+S would, and say how it went. A conflict overwrites nothing. */
  save(): Promise<{ ok: true } | { ok: false; reason: 'busy' | 'refused' | 'failed'; detail: string }>;
}

/** `file:read:result` as the editor consumes it. Every field past `content` is optional: an
 * older backend sends none of them, and the editor then behaves as it always did. */
export interface FileReadReply {
  content?: string;
  isNew?: boolean;
  resolvedPath?: string | null;
  version?: string | null;
  textEncoding?: string | null;
  newline?: string | null;
  mixedNewlines?: boolean;
  editable?: boolean;
  unsupportedReason?: string | null;
}

/** `file:write:result`: a success, or a conflict — never both. */
export interface FileWriteReply {
  success?: boolean;
  path?: string | null;
  version?: string | null;
  conflict?: { reason?: string; currentVersion?: string | null } | null;
}

export const ABSENT_VERSION = 'absent';

/**
 * Why a save cannot simply go ahead. The three daemon reasons, plus `unverified`: a restored
 * draft with no recorded baseline (written by a build that did not track versions) whose file
 * exists — nothing says whether the draft was based on what is there now.
 */
export type EditorConflictReason = 'modified' | 'deleted' | 'exists' | 'unverified';

export interface EditorConflict {
  reason: EditorConflictReason;
  /** The version on disk now, when known; an explicit overwrite replaces exactly this. */
  currentVersion: string | null;
}

export function conflictFromReply(reply: FileWriteReply): EditorConflict | null {
  const c = reply.conflict;
  if (!c || typeof c !== 'object') return null;
  const reason: EditorConflictReason =
    c.reason === 'deleted' || c.reason === 'exists' ? c.reason : 'modified';
  return { reason, currentVersion: typeof c.currentVersion === 'string' ? c.currentVersion : null };
}

/**
 * Whether a freshly read disk state contradicts the baseline a restored draft was based on.
 * Only asked when the host reports versions (`diskVersion` non-null): without them there is no
 * evidence either way, and the editor saves as it always did.
 */
export function restoredDraftConflict(
  baseVersion: string | null, diskVersion: string | null
): EditorConflict | null {
  if (diskVersion === null) return null;
  if (baseVersion === null) {
    // A legacy draft over a missing file has nothing to overwrite: saving it creates the file.
    return diskVersion === ABSENT_VERSION ? null : { reason: 'unverified', currentVersion: diskVersion };
  }
  if (baseVersion === diskVersion) return null;
  if (diskVersion === ABSENT_VERSION) return { reason: 'deleted', currentVersion: ABSENT_VERSION };
  if (baseVersion === ABSENT_VERSION) return { reason: 'exists', currentVersion: diskVersion };
  return { reason: 'modified', currentVersion: diskVersion };
}

export function conflictMessage(conflict: EditorConflict): string {
  switch (conflict.reason) {
    case 'modified':
      return 'This file changed on disk since you opened it. Your changes have not been saved.';
    case 'deleted':
      return 'This file was deleted or moved since you opened it. Your changes have not been saved.';
    case 'exists':
      return 'A file now exists at this path that was not there when you opened it. Your changes have not been saved.';
    case 'unverified':
      return 'This draft was kept by an earlier version that did not track file versions, so it may not be based on what is on disk now. Check before saving.';
  }
}

const ENCODING_LABELS: Record<string, string> = {
  'utf-8': 'UTF-8',
  'utf-8-bom': 'UTF-8 with BOM',
  'utf-16le': 'UTF-16 LE',
  'utf-16be': 'UTF-16 BE'
};

/** Footer label for how the file is stored, e.g. `UTF-16 LE · CRLF`. Null when unknown. */
export function describeEncoding(
  textEncoding: string | null | undefined,
  newline: string | null | undefined,
  mixedNewlines?: boolean
): string | null {
  const parts: string[] = [];
  if (textEncoding) parts.push(ENCODING_LABELS[textEncoding] ?? textEncoding.toUpperCase());
  if (newline) {
    const label = newline.toUpperCase();
    parts.push(mixedNewlines ? `mixed line endings (saves as ${label})` : label);
  }
  return parts.length > 0 ? parts.join(' · ') : null;
}

/** A plain-language reason a file is read-only, from the daemon's `unsupportedReason`. */
export function readOnlyMessage(reason: string | null | undefined): string {
  return `Read-only: ${reason || 'this file cannot be edited as text'}. Saving is disabled so the file cannot be damaged.`;
}

const lines = (text: string) => text.replace(/\r\n?/g, '\n');

/** The same text, whatever its line endings: the editor holds LF, the host writes the file's own. */
export const sameText = (a: string, b: string): boolean => lines(a) === lines(b);

export interface DiffLine {
  /** `same` in both; `disk` only in the file on disk; `draft` only in the unsaved buffer. */
  kind: 'same' | 'disk' | 'draft';
  text: string;
}

/** Above this many LCS cells (lines × lines, after trimming the common ends) only a small number of
 * changes is looked for, which costs by the changes and not by the lines. */
const MAX_DIFF_CELLS = 1_000_000;

/** More changed lines than this in so large a middle, and the two are shown without a line diff. */
const MAX_CHANGES = 1_000;

/**
 * Line diff of the disk copy against the draft, for the editor's Compare view. A plain LCS with
 * the common prefix and suffix trimmed first — conflicts are usually a few lines in a large file.
 * Null when the differing middle is too large to diff cheaply.
 */
export const diffLines = (disk: string, draft: string): DiffLine[] | null =>
  compareLines(lines(disk).split('\n'), lines(draft).split('\n'));

/** {@link diffLines} of lines already split, each taken as it is. */
export function compareLines(a: string[], b: string[]): DiffLine[] | null {
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start++;
  let endA = a.length;
  let endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) { endA--; endB--; }

  const midA = a.slice(start, endA);
  const midB = b.slice(start, endB);
  const n = midA.length;
  const m = midB.length;
  const around = (middle: DiffLine[]): DiffLine[] =>
    [...a.slice(0, start).map(same), ...middle, ...a.slice(endA).map(same)];
  if ((n + 1) * (m + 1) > MAX_DIFF_CELLS) {
    const few = fewChanges(midA, midB);
    return few && around(few);
  }

  // lcs[i][j] = LCS length of midA[i..] and midB[j..], flattened.
  const width = m + 1;
  const lcs = new Uint32Array((n + 1) * width);
  for (let i = n - 1; i >= 0; i--) {
    for (let j = m - 1; j >= 0; j--) {
      lcs[i * width + j] = midA[i] === midB[j]
        ? lcs[(i + 1) * width + j + 1] + 1
        : Math.max(lcs[(i + 1) * width + j], lcs[i * width + j + 1]);
    }
  }

  const out: DiffLine[] = [];
  let i = 0;
  let j = 0;
  while (i < n && j < m) {
    if (midA[i] === midB[j]) { out.push({ kind: 'same', text: midA[i] }); i++; j++; }
    else if (lcs[(i + 1) * width + j] >= lcs[i * width + j + 1]) out.push({ kind: 'disk', text: midA[i++] });
    else out.push({ kind: 'draft', text: midB[j++] });
  }
  while (i < n) out.push({ kind: 'disk', text: midA[i++] });
  while (j < m) out.push({ kind: 'draft', text: midB[j++] });
  return around(out);
}

const same = (text: string): DiffLine => ({ kind: 'same', text });

/**
 * The shortest way from `a` to `b` (Myers' greedy algorithm), or null when it takes more than {@link MAX_CHANGES} lines.
 * `k` is a diagonal: how many more lines of `a` than of `b` were used; `reach` has how far into `a` each one got.
 */
function fewChanges(a: string[], b: string[]): DiffLine[] | null {
  const reach = new Int32Array(2 * MAX_CHANGES + 3);
  const zero = MAX_CHANGES + 1;
  /** After each number of changes, the reach of its diagonals -d..d. */
  const steps: Int32Array[] = [];
  for (let d = 0; d <= MAX_CHANGES; d++) {
    for (let k = -d; k <= d; k += 2) {
      const adds = k === -d || (k !== d && reach[zero + k - 1] < reach[zero + k + 1]);
      let x = adds ? reach[zero + k + 1] : reach[zero + k - 1] + 1;
      while (x < a.length && x - k < b.length && a[x] === b[x - k]) x++;
      reach[zero + k] = x;
      if (x >= a.length && x - k >= b.length) return wayBack(a, b, steps);
    }
    steps.push(reach.slice(zero - d, zero + d + 1));
  }
  return null;
}

function wayBack(a: string[], b: string[], steps: Int32Array[]): DiffLine[] {
  const out: DiffLine[] = [];
  let [x, y] = [a.length, b.length];
  for (let d = steps.length; d > 0; d--) {
    const before = (k: number) => steps[d - 1][k + d - 1];
    const k = x - y;
    const adds = k === -d || (k !== d && before(k - 1) < before(k + 1));
    const from = adds ? before(k + 1) : before(k - 1);
    const start = adds ? from : from + 1;
    while (x > start) { out.push(same(a[--x])); y--; }
    if (adds) out.push({ kind: 'draft', text: b[--y] });
    else out.push({ kind: 'disk', text: a[--x] });
  }
  while (x > 0) out.push(same(a[--x]));
  return out.reverse();
}

/** The file an open editor saves to: the one it was opened on, or the one it was saved as since. */
export function editedFile(editor: { editingFilePath: string | null; editorIdentity: EditorFileIdentity | null }): string | null {
  const { editingFilePath, editorIdentity } = editor;
  return editingFilePath !== null && editorIdentity?.savedAs ? editorIdentity.resolvedPath : editingFilePath;
}

/** The identity fields of an editor attachment payload, or undefined when none were recorded. */
export function identityFromPayload(payload: Record<string, unknown> | null | undefined): EditorFileIdentity | undefined {
  const resolvedPath = payload?.resolvedPath;
  if (typeof resolvedPath !== 'string' || resolvedPath.length === 0) return undefined;
  const str = (v: unknown) => (typeof v === 'string' ? v : null);
  return {
    resolvedPath,
    hostKey: str(payload!.hostKey),
    baseVersion: str(payload!.baseVersion),
    textEncoding: str(payload!.textEncoding),
    newline: str(payload!.newline),
    mixedNewlines: payload!.mixedNewlines === true,
    ...(payload!.savedAs === true ? { savedAs: true } : {})
  };
}

/** The payload fields an identity contributes to the editor attachment. */
export function identityPayload(identity: EditorFileIdentity | null | undefined): Record<string, unknown> {
  if (!identity) return {};
  const out: Record<string, unknown> = { resolvedPath: identity.resolvedPath };
  if (identity.hostKey) out.hostKey = identity.hostKey;
  if (identity.baseVersion) out.baseVersion = identity.baseVersion;
  if (identity.textEncoding) out.textEncoding = identity.textEncoding;
  if (identity.newline) out.newline = identity.newline;
  if (identity.mixedNewlines) out.mixedNewlines = true;
  if (identity.savedAs) out.savedAs = true;
  return out;
}
