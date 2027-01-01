/**
 * What a tool call was for and what came of it, in the words and lines the chat shows: one line folded, the change, the
 * command or the file when opened. Pure. The tools are Claude Code's; one it does not know shows its input as given.
 */
import type { ChatMessage, ToolCallEntry, FileChange, SubagentInfo } from '$lib/stores/ai-chat.svelte';
import { EXIT_PLAN_MODE, denialOf } from './claude-messages';

type Input = Record<string, unknown>;

const str = (v: unknown): string | undefined => (typeof v === 'string' && v ? v : undefined);
const num = (v: unknown): number | undefined => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);
const isRecord = (v: unknown): v is Input => typeof v === 'object' && v !== null && !Array.isArray(v);
const records = (v: unknown): Input[] => (Array.isArray(v) ? v.filter(isRecord) : []);

/** A tool's kind, by the names the chat's icons go by (`KIND_ICON`). */
const KINDS: Record<string, string> = {
  Read: 'read', NotebookRead: 'read', LS: 'read',
  Edit: 'edit', MultiEdit: 'edit', Write: 'edit', NotebookEdit: 'edit',
  Bash: 'execute', PowerShell: 'execute', BashOutput: 'execute',
  Grep: 'search', Glob: 'search', ToolSearch: 'search',
  WebFetch: 'fetch', WebSearch: 'fetch',
  AskUserQuestion: 'question',
  [EXIT_PLAN_MODE]: 'plan'
};
export const toolKind = (name: string): string => KINDS[name] ?? 'other';

const SUBAGENT_TOOLS = new Set(['Agent', 'Task']);

/** The subagent a call starts, or undefined when it starts none. */
export function subagentFrom(name: string, input: Input): SubagentInfo | undefined {
  if (!SUBAGENT_TOOLS.has(name)) return undefined;
  return {
    name: str(input.name) ?? str(input.subagent_type) ?? 'subagent',
    assignment: str(input.description) ?? '',
    ...(input.run_in_background === true ? { background: true } : {})
  };
}

export function linesOf(text: string): string[] {
  const all = text.split('\n');
  if (all.at(-1) === '') all.pop();
  return all;
}

/** What a call changes in a file: as the CLI reports it with its result, before that as its input proposes it. */
export function changeOf(name: string, input: Input, detail?: Input): FileChange | undefined {
  if (KINDS[name] !== 'edit') return undefined;
  const path = str(detail?.filePath) ?? str(input.file_path) ?? str(input.notebook_path);
  if (!path) return undefined;
  const patch = records(detail?.structuredPatch).map((h) => ({
    oldStart: num(h.oldStart), newStart: num(h.newStart),
    lines: Array.isArray(h.lines) ? h.lines.filter((l): l is string => typeof l === 'string') : []
  }));
  const edits = Array.isArray(input.edits) ? records(input.edits) : [input];
  const known = { ...textsOf(edits, detail), ...originalOf(input, detail) };
  if (patch.length) return { path, hunks: patch, ...known };
  const hunks = edits.map((e) => ({
    lines: [
      ...linesOf(str(e.old_string) ?? '').map((l) => `-${l}`),
      ...linesOf(str(e.new_string) ?? str(e.content) ?? str(e.new_source) ?? '').map((l) => `+${l}`)
    ]
  })).filter((h) => h.lines.length);
  return { path, hunks, ...known };
}

function textsOf(edits: Input[], detail: Input | undefined): Pick<FileChange, 'texts'> {
  if (!edits.length || !edits.every((e) => typeof e.old_string === 'string' && typeof e.new_string === 'string')) return {};
  // The CLI may write another text than it was asked to (without the spaces at a line's end): its word counts.
  const said = edits.length === 1 && typeof detail?.oldString === 'string' && typeof detail.newString === 'string'
    ? { before: detail.oldString, after: detail.newString } : undefined;
  return { texts: edits.map((e) => ({
    ...(said ?? { before: e.old_string as string, after: e.new_string as string }), ...(e.replace_all === true ? { all: true as const } : {})
  })) };
}

/** The file before the call, where the CLI's account of it has that: it says null both for "none" and for "not told". */
function originalOf(input: Input, detail: Input | undefined): Pick<FileChange, 'original'> {
  if (typeof detail?.originalFile === 'string') return { original: detail.originalFile };
  if (detail?.type === 'create') return { original: null };
  // An edit that replaces nothing is taken only where the file is empty or not there.
  return detail && input.old_string === '' ? { original: '' } : {};
}

export function countChange(change: FileChange): { added: number; removed: number } {
  let added = 0;
  let removed = 0;
  for (const line of change.hunks.flatMap((h) => h.lines)) {
    if (line.startsWith('+')) added++;
    else if (line.startsWith('-')) removed++;
  }
  return { added, removed };
}

/** How many lines of a file a read gave, as the CLI counts them. */
export function linesRead(detail: Input | undefined): number | undefined {
  return isRecord(detail?.file) ? num(detail.file.numLines) : undefined;
}

/** How much text a call's input holds: counted with the chat's size like what it shows. */
export function sizeOfInput(value: unknown): number {
  if (typeof value === 'string') return value.length;
  if (Array.isArray(value)) return value.reduce((n: number, v) => n + sizeOfInput(v), 0);
  return isRecord(value) ? Object.values(value).reduce((n: number, v) => n + sizeOfInput(v), 0) : 0;
}

export interface TodoItem { text: string; state: 'pending' | 'in_progress' | 'completed' }

/** The to-do list a call writes, or null for any other call. */
export function todosOf(call: Pick<ToolCallEntry, 'name' | 'input'>): TodoItem[] | null {
  if (call.name !== 'TodoWrite') return null;
  return records(call.input.todos).flatMap((t) => {
    const text = str(t.content) ?? str(t.subject);
    const state = t.status === 'completed' || t.status === 'in_progress' ? t.status : 'pending';
    return text ? [{ text, state }] : [];
  });
}

/** The plan a call hands over, or null for any other call. */
export const planOf = (call: Pick<ToolCallEntry, 'name' | 'input'>): string | null =>
  (call.name === EXIT_PLAN_MODE ? str(call.input.plan) ?? null : null);

/** The version of a plan that the one of `callId` replaces: the plan before it, when the user said no to that. */
export function planBefore(messages: ChatMessage[], callId: string | undefined): string | undefined {
  const at = messages.findLastIndex((m) => m.role === 'tool' && m.id === callId);
  const before = messages.slice(0, at < 0 ? undefined : at).findLast((m): m is ToolCallEntry => m.role === 'tool' && planOf(m) !== null);
  return before?.state === 'denied' ? planOf(before) ?? undefined : undefined;
}

/** The questions of an `AskUserQuestion` call with their answers, in their order, as the CLI reports them with its result. */
export function answersIn(detail: Input | undefined): { question: string; answer: string }[] {
  const answers = detail?.answers;
  if (!isRecord(answers)) return [];
  return records(detail?.questions).flatMap((q) => {
    const question = str(q.question);
    const answer = question ? str(answers[question]) : undefined;
    return question && answer ? [{ question, answer }] : [];
  });
}

/** `path` as seen from the folder the agent works in. */
function from(root: string | null | undefined, path: string): string {
  const base = root?.replace(/[\\/]+$/, '');
  return base && path.startsWith(base) && /[\\/]/.test(path[base.length] ?? '') ? path.slice(base.length + 1) : path;
}

const firstLine = (text: string): string => text.trimStart().split('\n', 1)[0].trimEnd();

/** The first line of a text in Markdown, without its marks: the folded line is plain text. */
const firstLineOfMarkdown = (text: string): string => firstLine(text).replace(/^(?:[-*+]|#{1,6}|\d+\.)\s+/, '').replace(/\*\*|`/g, '');

/** The line's name for the call: a subagent goes by its own. */
export const callTitle = (call: ToolCallEntry): string =>
  call.subagent?.name ?? (call.name === 'TodoWrite' ? 'To-do list' : call.name === EXIT_PLAN_MODE ? 'Plan' : call.name);

/** What the call is about: the file, the command, the search, the assignment. */
export function callTarget(call: ToolCallEntry, root?: string | null): string {
  if (call.subagent) return call.subagent.assignment;
  if (todosOf(call)) return '';
  const { input } = call;
  const path = str(input.file_path) ?? str(input.notebook_path);
  if (path) return from(root, path);
  if (str(input.command)) return firstLine(input.command as string);
  if (str(input.pattern)) return str(input.path) ? `${input.pattern} in ${from(root, input.path as string)}` : input.pattern as string;
  if (Array.isArray(input.questions)) {
    const asked = records(input.questions);
    return firstLine(str(asked[0]?.question) ?? '') + (asked.length > 1 ? ` (and ${asked.length - 1} more)` : '');
  }
  if (str(input.plan)) return firstLineOfMarkdown(input.plan as string);
  const said = str(input.subject) ?? str(input.query) ?? str(input.url) ?? str(input.description)
    ?? Object.values(input).find((v): v is string => typeof v === 'string' && v !== '');
  return said ? firstLine(said) : '';
}

const counted = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;

/** What came of it, in a few words; empty while it runs and where there is nothing to say. */
export function callOutcome(call: ToolCallEntry): string {
  const todos = todosOf(call);
  if (todos) return `${todos.filter((t) => t.state === 'completed').length} of ${todos.length} done`;
  if (call.state === 'failed') return firstLine(call.content.replace(/^Error: /, '')) || 'failed';
  if (call.state === 'denied') {
    const reason = denialOf(call.content)?.reason;
    return reason ? `Denied by you: ${firstLine(reason)}` : 'Denied by you';
  }
  if (call.state !== 'done') return '';
  if (call.subagent) return firstLineOfMarkdown(call.content);
  if (call.change) {
    const { added, removed } = countChange(call.change);
    return `+${added} −${removed}`;
  }
  if (call.fileLines !== undefined) return counted(call.fileLines, 'line');
  if (toolKind(call.name) === 'execute') return call.content.trim() ? counted(linesOf(call.content).length, 'line') : 'no output';
  return '';
}

/** What stands above the output of an opened call: the whole command, or the input of a tool nothing else is known of. */
export function callInput(call: ToolCallEntry): string {
  if (str(call.input.command)) return call.input.command as string;
  if (call.subagent) return str(call.input.prompt) ?? '';
  if (call.change || call.fileLines !== undefined || todosOf(call) || call.answers || planOf(call) !== null) return '';
  return Object.entries(call.input).map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`).join('\n');
}

/** The first `max` lines of a long text, and how many it has; null when it is short enough to show whole. */
export function capLines(all: string[], max: number, maxChars: number): { shown: string[]; total: number } | null {
  let chars = 0;
  let n = 0;
  while (n < all.length && n < max && chars <= maxChars) chars += all[n++].length;
  if (n === all.length && chars <= maxChars) return null;
  const shown = all.slice(0, n);
  if (chars > maxChars) shown[n - 1] = shown[n - 1].slice(0, Math.max(0, shown[n - 1].length - (chars - maxChars))) + '…';
  return { shown, total: all.length };
}
