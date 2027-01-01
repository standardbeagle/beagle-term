/**
 * Every file a chat changed, as far as its agent said so, and what came of all its edits of each: the file as it was before
 * the first one against the file as it is now. Nothing is guessed: where the file before cannot be told, the edits are given
 * one by one, and it says why. Reads what the chat's calls say; the file as it is now is read by the caller.
 */
import type { ChatMessage, FileChange, ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import { readCallResult, type AcpCallResult } from '$lib/stores/acp-call-results.svelte';
import { parseTurnFold, type ChatTurnFold } from '$lib/stores/chat-turn-fold';
import { createClaudeTranscript } from '$lib/stores/claude-transcript';
import { HANDOVER_MARKER_SUBTYPE } from '$lib/stores/claude-handover';
import { resolveAgentPath } from './agent-path-links';
import { base64ToBytes } from './base64';
import { classifyClaudeMessage } from './claude-messages';
import { createClaudeOutputParser, OUTPUT_MISSING_SUBTYPE } from './claude-pty';
import { applyEdits, changeBetween, type ProposedChange } from './proposed-change';
import { toolKind } from './tool-call';

/** A part of a file, before and after one edit. `before` is null where there was no file. */
interface Passage { before: string | null; after: string }

/** One edit of one file that the agent reported. */
export interface ReportedEdit {
  /** The whole file before it; null for none, missing where nobody said. */
  original?: string | null;
  /** What it replaced, as it was written. */
  texts?: FileChange['texts'];
  /** The whole file after it. */
  whole?: string;
  /** What is shown of it alone, with the lines around it where they are known. */
  passages: Passage[];
  /** The passages have those lines, so they can be found in the file. */
  placed: boolean;
  /** There was more to it than was kept. */
  cut: boolean;
}

export interface ChangedFile { path: string; edits: ReportedEdit[] }

export interface ChatChanges {
  /** In the order the chat first touched them. */
  files: ChangedFile[];
  /** How many commands the chat ran: what they changed nobody says. */
  commands: number;
  /** Calls that changed a file, whose agent did not say what: the file, or the call's title. */
  untold: string[];
  /** Why this may not be all, for the user. */
  gaps: string[];
}

/** What all edits of a file come to. */
export type CombinedChange =
  /** `note`: what else is in it, or is not. */
  | { together: true; change: ProposedChange; note: string }
  | { together: false; why: string };

/** What was read of a chat, when its host could not give all of it: then it is the newest part. */
export const withMissing = (changes: ChatChanges, missing: string | null): ChatChanges =>
  (missing === null ? changes : { ...changes, gaps: [`The older part of the chat could not be read, so files may be missing here: ${missing}`, ...changes.gaps] });

const unix = (s: string): string => s.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n');

function groupByFile(edits: { path: string; edit: ReportedEdit }[], folder: string | null | undefined): ChangedFile[] {
  const files = new Map<string, ChangedFile>();
  for (const { path, edit } of edits) {
    const full = resolveAgentPath(path, folder);
    const file = files.get(full);
    if (file) file.edits.push(edit);
    else files.set(full, { path: full, edits: [edit] });
  }
  return [...files.values()];
}

/** Between two pages of a long chat the window answers the user. */
const pause = () => new Promise<void>((resolve) => { setTimeout(resolve); });

// --- /claude ---

const RUNS_COMMANDS = new Set(['Bash', 'PowerShell']);

/** What the calls of a `/claude` chat changed. */
export function changesOfCalls(messages: ChatMessage[], folder?: string | null): ChatChanges {
  const calls = messages.filter((m): m is ToolCallEntry => m.role === 'tool');
  return {
    files: groupByFile(calls.flatMap((call) =>
      (call.change && call.state === 'done' ? [{ path: call.change.path, edit: editOf(call, call.change) }] : [])), folder),
    commands: calls.filter((c) => RUNS_COMMANDS.has(c.name) && c.state !== 'denied').length,
    untold: [],
    gaps: []
  };
}

function editOf(call: ToolCallEntry, change: FileChange): ReportedEdit {
  const side = (lines: string[], sign: string) => lines.filter((l) => l[0] === ' ' || l[0] === sign).map((l) => l.slice(1)).join('\n');
  return {
    ...(change.original !== undefined ? { original: change.original } : {}),
    ...(change.texts ? { texts: change.texts } : {}),
    ...(call.name === 'Write' && typeof call.input.content === 'string' ? { whole: call.input.content } : {}),
    passages: change.hunks.map(({ lines }) => ({ before: change.original === null ? null : side(lines, '-'), after: side(lines, '+') })),
    placed: change.hunks.length > 0 && change.hunks.every((h) => h.oldStart !== undefined),
    cut: false
  };
}

/** The same from the pages of the chat's record, the oldest first. Only its calls are read, so a long chat costs little. */
export async function changesInClaudeRecord(pages: string[][], folder?: string | null): Promise<ChatChanges> {
  const transcript = createClaudeTranscript();
  const parser = createClaudeOutputParser();
  const gaps = new Set<string>();
  let calls: ChatMessage[] = [];
  const read = (raws: unknown[]) => {
    for (const raw of raws) {
      const msg = classifyClaudeMessage(raw);
      if (msg.type === 'system' && msg.subtype === OUTPUT_MISSING_SUBTYPE) gaps.add(`Part of the chat is missing (${msg.detail}).`);
      // With words of its own the mark is another one: what is above goes on here.
      else if (msg.type === 'system' && msg.subtype === HANDOVER_MARKER_SUBTYPE && !msg.detail) gaps.add('The chat was continued in a terminal for a while. What was changed there is not listed.');
      else if (msg.type === 'user' && msg.toolResults.length > 0) calls = transcript.apply(calls, msg);
      else if (msg.type === 'assistant' && msg.message) {
        const content = msg.message.content.filter((c) => c.type === 'tool_use' && ['edit', 'execute'].includes(toolKind(c.name ?? '')));
        if (content.length > 0) calls = transcript.apply(calls, { ...msg, message: { ...msg.message, content } });
      }
    }
  };
  for (const page of pages) {
    for (const chunk of page) read(parser.push(base64ToBytes(chunk)));
    await pause();
  }
  read(parser.flush());
  return { ...changesOfCalls(calls, folder), gaps: [...gaps] };
}

// --- /acp ---

/** Kept of one call by its host (`ChatFileChange.MaxFiles`). */
const MAX_FILES_OF_CALL = 20;
const CHANGES_FILES = new Set(['edit', 'delete', 'move']);

/** What the calls of an `/acp` chat changed: `results` in the order they came, `folds` in that of the turns. */
export function changesOfResults(results: [string, AcpCallResult][], folds: ChatTurnFold[], folder?: string | null): ChatChanges {
  const rows = folds.flatMap((f) => f.rows);
  const states = new Map(rows.map((r) => [r.id, r.status]));
  // A turn of very many calls does not list them all, and one its host did not live to end is not on record.
  const told = results.filter(([id, r]) => r.changes.length > 0 && (states.get(id) ?? 'completed') === 'completed');
  const ids = new Set(told.map(([id]) => id));
  const gaps: string[] = [];
  if (told.some(([id]) => !states.has(id))) gaps.push('Of some of these edits it is not on record whether they were made.');
  if (told.some(([, r]) => r.changes.length >= MAX_FILES_OF_CALL)) gaps.push(`Of a call that changes many files, only the first ${MAX_FILES_OF_CALL} are kept.`);
  if (folds.some((f) => f.rowsOmitted > 0)) gaps.push('A turn made more calls than are listed. Edits among them that came without a diff are not named.');
  return {
    files: groupByFile(told.flatMap(([, { changes }]) => changes.map(({ path, before, after, cut }) => ({
      path,
      edit: { ...(before === null ? { original: null, ...(cut ? {} : { whole: after }) } : {}), passages: [{ before, after }], placed: true, cut }
    }))), folder),
    commands: folds.reduce((n, f) => n + f.counts.commands, 0),
    untold: [...new Set(rows.filter((r) => CHANGES_FILES.has(r.kind) && r.status === 'completed' && !ids.has(r.id)).map((r) => (r.kind === 'edit' && r.path) || r.title))],
    gaps
  };
}

/**
 * The same from the pages of the chat's record, the oldest first. A turn is on record once it is over: `live` has the folds
 * this window knows, that of the running turn among them.
 */
export async function changesInAcpRecord(pages: string[][], folder?: string | null, live: () => ChatTurnFold[] = () => []): Promise<ChatChanges> {
  const results = new Map<string, AcpCallResult>();
  const folds = new Map<string, ChatTurnFold>();
  const nameOf = (fold: ChatTurnFold) => `${fold.ordinal}:${fold.startedAt}`;
  let gap = false;
  for (const page of pages) {
    for (const line of page) {
      if (!/"acp\.(?:callResult|turnFold|gap)"/.test(line)) continue;
      let said: { method?: unknown; params?: { fold?: unknown; prompt?: unknown } };
      try { said = JSON.parse(line); } catch { continue; /* one bad line does not cost the page */ }
      if (said.method === 'acp.callResult') {
        const read = readCallResult(said.params);
        if (read?.result.changes) results.set(read.id, { omitted: 0, changes: read.result.changes });
      } else if (said.method === 'acp.turnFold') {
        const fold = parseTurnFold(said.params?.fold);
        if (fold) folds.set(nameOf(fold), fold);
      } else if (said.method === 'acp.gap' && said.params?.prompt !== true) gap = true;
    }
    await pause();
  }
  for (const fold of live()) if (!folds.has(nameOf(fold))) folds.set(nameOf(fold), fold);
  const changes = changesOfResults([...results], [...folds.values()], folder);
  return gap ? { ...changes, gaps: ['Part of the chat is missing.', ...changes.gaps] } : changes;
}

// --- All edits of a file together ---

/** `now`: the file as it is; null when it is not there. */
export function combinedChange({ edits }: ChangedFile, now: string | null): CombinedChange {
  const current = now === null ? null : unix(now);
  // What the first edits were made to is known from the first one that says it, and from the file itself otherwise.
  const known = edits.findIndex((e) => e.original !== undefined);
  let before: string | null = known < 0 ? current : asText(edits[known].original);
  if (known !== 0) {
    if (before === null) {
      return apart(known < 0 ? 'The file is deleted now' : 'The file was written anew between the edits');
    }
    for (const edit of edits.slice(0, known < 0 ? undefined : known).reverse()) {
      const undone = without(before, edit);
      if (undone === null) return apart(edit.cut ? 'Only part of an edit was kept' : 'An edit cannot be found in the file any more, or not for certain');
      before = undone;
    }
  }
  const created = before === null;
  if (current === null) {
    return { together: true, change: changeBetween(before, null, created ? 'Created in this chat, and deleted since' : 'Deleted since'), note: '' };
  }
  return { together: true, change: changeBetween(before, current, created ? 'New file' : ''), note: noteOn(edits, known, current) };
}

const apart = (why: string): CombinedChange => ({ together: false, why: `${why}, so the edits cannot be shown as one change. They are, one by one:` });
const asText = (original: string | null | undefined): string | null => (typeof original === 'string' ? unix(original) : null);

function noteOn(edits: ReportedEdit[], known: number, current: string): string {
  if (known < 0) return 'Worked out from the reported edits. What else changed in this file is not shown.';
  let left = asText(edits[known].original);
  for (const edit of edits.slice(known)) {
    const next = withEdit(left, edit);
    if (next === null) return 'Something else may have changed this file too. That is part of what is shown.';
    left = next;
  }
  return left === current ? '' : 'This is not what the reported edits alone come to: something else changed the file too. That is part of what is shown.';
}

/** The text after the edit; null when it cannot be told. */
function withEdit(text: string | null, edit: ReportedEdit): string | null {
  if (edit.whole !== undefined) return unix(edit.whole);
  if (edit.texts) {
    const done = applyEdits(text, edit.texts.map((t) => ({ old_string: t.before, new_string: t.after, replace_all: t.all })));
    return 'text' in done ? done.text : null;
  }
  return edit.cut || !edit.placed || text === null ? null
    : inPlace(text, edit.passages.map((p) => ({ from: p.before ?? '', to: p.after })));
}

/** The text before the edit, from the one after it; null when it cannot be told for certain. */
function without(text: string, edit: ReportedEdit): string | null {
  if (edit.cut) return null;
  const exact = edit.texts && inPlace(text, edit.texts.map((t) => ({ from: t.after, to: t.before })).reverse());
  return exact ?? (edit.placed && edit.passages.every((p) => p.before !== null)
    ? inPlace(text, edit.passages.map((p) => ({ from: p.after, to: p.before! })).reverse()) : null);
}

/** Puts each text in the place of the one it replaces, which must be there exactly once. */
function inPlace(text: string, replacements: { from: string; to: string }[]): string | null {
  let next = text;
  for (const { from, to } of replacements.map((r) => ({ from: unix(r.from), to: unix(r.to) }))) {
    // An empty text is in every place, and says something only of a whole file.
    if (!from || !to) {
      if (next !== from) return null;
      next = to;
      continue;
    }
    const at = next.indexOf(from);
    if (at < 0 || next.indexOf(from, at + 1) >= 0) return null;
    next = next.slice(0, at) + to + next.slice(at + from.length);
  }
  return next;
}
