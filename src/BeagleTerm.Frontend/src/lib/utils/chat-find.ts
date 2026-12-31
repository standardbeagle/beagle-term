/**
 * Finding in a chat: which of its entries hold what the user looks for, folded or not, and where in the page that is.
 * The entries are read from the transcript, not from the page: folded work is not in the page until it is opened.
 */
import { getContext, setContext } from 'svelte';
import type { ProseMessage, ToolCallEntry } from '$lib/stores/ai-chat.svelte';
import type { TranscriptItem } from '$lib/stores/chat-turn-fold';
import { callInput, callOutcome, callTarget, callTitle, planOf, todosOf } from './tool-call';
import { stripAnsi } from './claude-pty';

/** One thing in the transcript that can be found: a message, a thought, a tool call, a turn's folded work. */
export interface FindEntry {
  /** Its element's `data-entry`. */
  id: string;
  /** The folds that must be open for its text to be in the page, the outer one first. */
  opens: string[];
  text: string;
}

const proseText = (m: ProseMessage) =>
  m.role === 'assistant' ? m.content.replace(/\*\*|`/g, '').replace(/\[([^\]\n]*)\]\([^)\n]*\)/g, '$1') : m.content;

function callText(call: ToolCallEntry): string {
  return [
    callTitle(call), callTarget(call), callOutcome(call), callInput(call), planOf(call),
    ...(todosOf(call) ?? []).map((t) => t.text),
    ...(call.change ? [call.change.path, ...call.change.hunks.flatMap((h) => h.lines)] : []),
    ...(call.answers ?? []).flatMap((a) => [a.question, a.answer]),
    stripAnsi(call.content)
  ].filter(Boolean).join('\n');
}

/** The calls made under `call`, each with the folds around it. */
function callEntries(call: ToolCallEntry, nested: ToolCallEntry[], outer: string[]): FindEntry[] {
  const opens = [...outer, call.id];
  return [
    { id: call.id, opens, text: callText(call) },
    ...nested.filter((c) => c.parentId === call.id).flatMap((c) => callEntries(c, nested, opens))
  ];
}

/** An item is a new object when anything of it changed (`layoutTranscript`), so its text is read once. */
const read = new WeakMap<TranscriptItem, FindEntry[]>();

function entriesOf(item: TranscriptItem): FindEntry[] {
  switch (item.kind) {
    case 'message': return [{ id: item.message.id, opens: [], text: proseText(item.message) }];
    case 'thinking': return [{ id: item.thought.id, opens: [item.thought.id], text: item.thought.content }];
    case 'call': return callEntries(item.call, item.nested, []);
    case 'fold': return [{
      id: 'fold:' + item.key, opens: [item.key],
      text: [...item.fold.rows.map((r) => r.title), ...item.folded.map((m) => m.content)].join('\n')
    }];
  }
}

/** The entries that hold `query`, in the order of the transcript. Upper and lower case are the same. */
export function findInChat(items: TranscriptItem[], query: string): FindEntry[] {
  const wanted = query.toLowerCase();
  if (!wanted.trim()) return [];
  return items.flatMap((item) => {
    let entries = read.get(item);
    if (!entries) read.set(item, (entries = entriesOf(item)));
    return entries.filter((e) => e.text.toLowerCase().includes(wanted));
  });
}

/** Where `query` stands in an entry's element, without the entries inside it. */
export function rangesIn(element: Element, query: string): Range[] {
  const nodes: { node: Text; from: number }[] = [];
  let text = '';
  const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode() as Text | null; n; n = walker.nextNode() as Text | null) {
    if (n.parentElement?.closest('[data-entry]') !== element) continue;
    nodes.push({ node: n, from: text.length });
    text += n.data;
  }
  const lower = text.toLowerCase();
  // A letter whose small form is longer (İ) would shift every place after it.
  const hay = lower.length === text.length ? lower : text;
  const wanted = query.toLowerCase();
  const ranges: Range[] = [];
  let at = 0;
  for (let i = wanted ? hay.indexOf(wanted) : -1; i >= 0; i = hay.indexOf(wanted, i + wanted.length)) {
    const place = (offset: number) => {
      while (at + 1 < nodes.length && nodes[at + 1].from <= offset) at++;
      return [nodes[at].node, offset - nodes[at].from] as const;
    };
    const range = document.createRange();
    range.setStart(...place(i));
    const [last, offset] = place(i + wanted.length - 1);
    range.setEnd(last, offset + 1);
    ranges.push(range);
  }
  return ranges;
}

/**
 * Which prompt a step from here goes to: an index into `tops` (where each prompt begins, from the top of the view, in
 * order), or null when there is none that way. A prompt at the top of the view is the one the reader is at.
 */
export function promptStep(tops: number[], back: boolean, slack = 8): number | null {
  const i = back ? tops.findLastIndex((t) => t < -slack) : tops.findIndex((t) => t > slack);
  return i < 0 ? null : i;
}

const KEY = Symbol('chat-find');

/** What the user looks for in the chat around a component ('' while they do not): a text cut short shows it all when it holds that. */
export function setChatFind(query: () => string): void {
  setContext(KEY, query);
}
export function getChatFind(): () => string {
  return getContext<(() => string) | undefined>(KEY) ?? (() => '');
}
