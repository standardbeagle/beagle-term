/**
 * What a permission request to change a file would do to it: the lines, numbered and with their surroundings, worked out
 * against the file as it is on the agent's host now. Nothing is guessed: where the file cannot be read, or is not what the
 * edit was written for, the change is not shown, and it says why. Pure; the file is read by the caller.
 */
import type { RpcOutcome } from '$lib/stores/rpc';
import type { ClaudePermissionRequest } from './claude-messages';
import { compareLines, type DiffLine, type FileReadReply } from './editor-file';
import { toolKind } from './tool-call';

export interface ChangeRow {
  /** `gap`: unchanged lines that are left out, {@link ChangeRow.count} of them. */
  kind: 'same' | 'added' | 'removed' | 'gap';
  text: string;
  /** Its line in the file before, and after. */
  before?: number;
  after?: number;
  count?: number;
  /** Of a very long line: the first and last characters that are different, where the other version of it is known. */
  differs?: { from: number; to: number };
}

export type ProposedChange =
  | {
      shown: true;
      /** What happens to the file, where it is more than an edit. */
      what: string;
      rows: ChangeRow[];
      added: number;
      removed: number;
      /** False where nobody said which lines of the file these are. */
      numbered: boolean;
    }
  | { shown: false; why: string };

type Request = Pick<ClaudePermissionRequest, 'tool' | 'input' | 'path'>;
type Input = Record<string, unknown>;

/** Unchanged lines around a change. */
const AROUND = 3;

/** A line longer than this is shown around what changes in it. */
export const LONG_LINE = 1_000;

const isRecord = (v: unknown): v is Input => typeof v === 'object' && v !== null && !Array.isArray(v);
const text = (v: unknown): string => (typeof v === 'string' ? v : '');
const unix = (s: string): string => s.replace(/\r\n/g, '\n');
const refused = (why: string): ProposedChange => ({ shown: false, why });

/** Whether the request is one to change a file, whose lines can be shown. */
export const changesFile = (request: Pick<Request, 'tool' | 'path'>): boolean => toolKind(request.tool) === 'edit' && !!request.path;

/** The change `request` proposes, against the file that `read` gives. */
export async function proposedChange(request: Request, read: (path: string) => Promise<RpcOutcome<FileReadReply>>): Promise<ProposedChange> {
  if (!request.path) return refused('Claude did not say which file it changes.');
  const outcome = await read(request.path);
  if (!outcome.ok) return refused(`The file could not be read: ${outcome.error.message}`);
  const file = outcome.value;
  if (file.editable === false) return refused(`The file is not text that can be compared: ${file.unsupportedReason || 'its content is not readable as text'}.`);
  if (typeof file.content !== 'string') return refused('The file could not be read.');
  const now = file.isNew ? null : unix(file.content);
  switch (request.tool) {
    case 'Write':
      return changeBetween(now === null ? null : file.content, text(request.input.content), now === null ? 'New file' : 'Overwrites the whole file');
    case 'NotebookEdit': return cellChange(now, request.input);
    default: return editChange(now, request.input);
  }
}

function editChange(now: string | null, input: Input): ProposedChange {
  const edits = Array.isArray(input.edits) ? input.edits.filter(isRecord) : [input];
  if (edits.length === 0) return refused('Claude sent no edit.');
  const done = applyEdits(now, edits);
  return 'why' in done ? refused(done.why) : changeBetween(now, done.text, now === null ? 'New file' : '');
}

/** The text after Claude's `edits` of it, each an input of its Edit tool; or why one cannot be made. Null: no file. */
export function applyEdits(now: string | null, edits: Input[]): { text: string } | { why: string } {
  const refused = (why: string) => ({ why });
  let next = now;
  for (const [i, edit] of edits.entries()) {
    const which = edits.length > 1 ? `Edit ${i + 1} of ${edits.length}` : 'This edit';
    const from = unix(text(edit.old_string));
    const to = unix(text(edit.new_string));
    if (!from) {
      // The tool's way to make a file: nothing to replace, and nothing there.
      if (next) return refused(`${which} names no text to replace, and the file is not empty.`);
      next = to;
      continue;
    }
    if (next === null) return refused('The file to edit does not exist.');
    const parts = next.split(from);
    if (parts.length === 1) return refused(`${which} does not match the file as it is now.`);
    if (parts.length > 2 && edit.replace_all !== true) {
      return refused(`${which} does not say which place it means: the text it replaces is in the file ${parts.length - 1} times.`);
    }
    // As Claude Code does it: text replaced by nothing takes the end of its line with it.
    const wholeLines = !to && !from.endsWith('\n') && next.includes(`${from}\n`);
    next = wholeLines ? next.split(`${from}\n`).join('') : parts.join(to);
  }
  return { text: next ?? '' };
}

function cellChange(now: string | null, input: Input): ProposedChange {
  if (now === null) return refused('The notebook to edit does not exist.');
  let cells: Input[];
  try {
    const book: unknown = JSON.parse(now);
    if (!isRecord(book) || !Array.isArray(book.cells)) return refused('The file is not a notebook that can be read.');
    cells = book.cells.filter(isRecord);
  } catch {
    return refused('The file is not a notebook that can be read.');
  }
  const id = text(input.cell_id);
  // Claude Code counts the cells of a notebook without ids: `cell-0` is the first.
  const counted = /^cell-(\d+)$/.exec(id);
  const named = cells.findIndex((c) => c.id === id);
  const at = named >= 0 ? named : counted && Number(counted[1]) < cells.length ? Number(counted[1]) : -1;
  if (id && at < 0) return refused(`The notebook has no cell “${id}” now.`);
  const next = unix(text(input.new_source));
  if (input.edit_mode === 'insert') return changeBetween(null, next, `New ${text(input.cell_type) || 'code'} cell ${id ? `after cell ${at + 1}` : 'at the start'}`);
  if (!id) return refused('Claude did not say which cell it changes.');
  const { source, cell_type: type } = cells[at];
  const old = unix(Array.isArray(source) ? source.map(text).join('') : text(source));
  if (input.edit_mode === 'delete') return changeBetween(old, null, `Deletes cell ${at + 1}`);
  const becomes = text(input.cell_type);
  return changeBetween(old, next, `Cell ${at + 1}${becomes && becomes !== type ? `, which becomes ${becomes}` : ''}`);
}

/** From one text to another; null is no text at all, as before a new file. `numbered`: they are the whole of it. */
export function changeBetween(before: string | null, after: string | null, what = '', numbered = true): ProposedChange {
  const all = compare(before === null ? null : unix(before), after === null ? null : unix(after));
  const rows: ChangeRow[] = [];
  let [b, a] = [0, 0];
  for (const { kind, text } of all) {
    rows.push(kind === 'same' ? { kind, text, before: ++b, after: ++a }
      : kind === 'disk' ? { kind: 'removed', text, before: ++b } : { kind: 'added', text, after: ++a });
  }
  const endsBefore = before ? before.endsWith('\n') : null;
  const endsAfter = after ? after.endsWith('\n') : null;
  const ending = endsBefore === null || endsAfter === null || endsBefore === endsAfter ? ''
    : endsAfter ? 'adds the newline at the end' : 'removes the newline at the end';
  return {
    shown: true, numbered,
    what: [what, ending, lineEndsChange(before, after)].filter(Boolean).join(', ').replace(/^./, (c) => c.toUpperCase()),
    rows: withGaps(withDifferences(rows)),
    added: rows.filter((r) => r.kind === 'added').length,
    removed: rows.filter((r) => r.kind === 'removed').length
  };
}

function compare(before: string | null, after: string | null): DiffLine[] {
  const lines = (s: string, kind: DiffLine['kind']): DiffLine[] => withoutLastNewline(s).split('\n').map((text) => ({ kind, text }));
  if (!before) return after ? lines(after, 'draft') : [];
  if (!after) return lines(before, 'disk');
  // Null: too many changed lines to find what they have in common. All of the old and all of the new is as true, only longer.
  return compareLines(withoutLastNewline(before).split('\n'), withoutLastNewline(after).split('\n'))
    ?? [...lines(before, 'disk'), ...lines(after, 'draft')];
}

/** The lines are compared without their ends, so a file that gets other ones is told in words. */
function lineEndsChange(before: string | null, after: string | null): string {
  const ends = (s: string | null) => {
    const all = s?.match(/\r?\n/g) ?? [];
    const crlf = all.filter((end) => end === '\r\n').length;
    return all.length === 0 ? null : crlf === 0 ? 'LF' : crlf === all.length ? 'CRLF' : 'mixed';
  };
  const [was, becomes] = [ends(before), ends(after)];
  return was && becomes && was !== becomes ? `line endings change from ${was} to ${becomes}` : '';
}

/** Marks where a very long line differs from the one it takes the place of. */
function withDifferences(rows: ChangeRow[]): ChangeRow[] {
  for (let i = 0; i < rows.length; i++) {
    if (rows[i].kind === 'same') continue;
    const run: ChangeRow[] = [];
    while (i < rows.length && rows[i].kind !== 'same') run.push(rows[i++]);
    const [removed, added] = [run.filter((r) => r.kind === 'removed'), run.filter((r) => r.kind === 'added')];
    removed.slice(0, added.length).forEach((old, n) => {
      const [a, b] = [old.text, added[n].text];
      if (Math.max(a.length, b.length) <= LONG_LINE) return;
      let from = 0;
      while (from < a.length && from < b.length && a[from] === b[from]) from++;
      let end = 0;
      while (end < a.length - from && end < b.length - from && a[a.length - 1 - end] === b[b.length - 1 - end]) end++;
      old.differs = { from, to: a.length - end };
      added[n].differs = { from, to: b.length - end };
    });
  }
  return rows;
}

const withoutLastNewline = (s: string): string => (s.endsWith('\n') ? s.slice(0, -1) : s);

/** The rows with only {@link AROUND} unchanged ones left beside each change. */
function withGaps(rows: ChangeRow[]): ChangeRow[] {
  const near = new Uint8Array(rows.length);
  rows.forEach((row, i) => {
    if (row.kind !== 'same') near.fill(1, Math.max(0, i - AROUND), i + AROUND + 1);
  });
  const out: ChangeRow[] = [];
  rows.forEach((row, i) => {
    const last = out.at(-1);
    if (near[i]) out.push(row);
    else if (last?.kind === 'gap') last.count!++;
    else out.push({ kind: 'gap', text: '', count: 1 });
  });
  return out;
}
