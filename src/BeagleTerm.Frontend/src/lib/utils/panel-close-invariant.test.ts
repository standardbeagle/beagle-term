import { describe, it, expect } from 'vitest';
import { closePanel, lossQuestion } from './panel-close';

/**
 * A panel's × closes it in one press, with at most one confirmation and only when work would be lost
 * (`panel-close.ts`, the user's standing rule). This scans every component's buttons:
 *
 * - A close control — a button labelled "Close…", or whose test id or class names a close — carries
 *   `data-panel-close`, the mark that it was written to the rule. A new panel cannot add a × that
 *   skips it.
 * - A marked button's handler only closes: no dismiss, kill, end, stop, next or advance in it (the
 *   notice column's × used to dismiss the notice and open the next one, so it cycled instead of
 *   closing), and its label does not say it ends or dismisses anything.
 * - A close handler that asks goes through `closePanel`, never a bare `confirm(`: one question, and one
 *   that names the loss.
 *
 * What a press does is pinned by each panel's own mounted test (NoticeColumn's "× closes the whole
 * column whatever waits" among them); this keeps the next × honest. An exception goes in
 * {@link ALLOWED} with why; one that no longer matches fails, so the list only shrinks.
 */

const sources = import.meta.glob<string>('/src/**/*.svelte', { query: '?raw', import: 'default', eager: true });

/** `<file>::<data-testid or label>` → why this close control is not held to the rule. */
const ALLOWED: Record<string, string> = {
  'lib/components/surfaces/SurfaceCard.svelte::Dismiss':
    'deliberate: the card IS the surface, so closing it is dismissing it, in one press; nothing of the user\'s is lost',
  'lib/components/AcpChat.svelte::acp-permission-dismiss':
    'deliberate: a permission prompt whose request already failed; its Dismiss only takes the dead prompt away',
  'lib/components/AiChat.svelte::chat-close':
    'debt: the × ends the agent (acp:close / process:kill); fixed by "a chat\'s × detaches" (PR 2 of panel-close)',
  'lib/components/PaneCloseButton.svelte::pane-close':
    'debt: a tile\'s × ends a running agent or terminal behind a confirm; fixed by "a tile\'s × detaches" (PR 2)',
  'lib/components/AgentHost.svelte::Close':
    'debt: closing a chat still restoring kills its process; PR 2',
  'lib/components/BrowserHost.svelte::Close':
    'debt: closing a page still loading kills its process record; PR 2',
  'lib/components/ConsoleTarget.svelte::Close':
    'debt: the second press of an inline confirm that is asked even for an idle shell; PR 2',
  "lib/components/ConsoleTarget.svelte::Close ${m.label}'s shell":
    'debt: asks inline even for an idle shell; PR 2',
  'lib/components/FileEditor.svelte::Close (Ctrl+Q — has unsaved changes)':
    'debt: asks before dropping the draft instead of keeping it; fixed by "the editor keeps its draft" (PR 3)',
  'lib/components/viewers/ViewerOverlay.svelte::Close':
    'debt: Close walks back through the folders a file was opened from instead of closing; PR 3',
  'lib/components/viewers/ViewerOverlay.svelte::Close (Esc)': 'debt: as above; PR 3',
  'lib/components/viewers/MarkdownViewer.svelte::Close (Esc)': 'debt: as above; PR 3',
  'lib/components/viewers/MediaViewer.svelte::Close (Esc)': 'debt: as above; PR 3',
  'lib/components/viewers/TextViewer.svelte::Close (Esc)': 'debt: as above; PR 3',
  'lib/components/viewers/TreeViewer.svelte::Close (Esc)': 'debt: as above; PR 3'
};

interface Button {
  file: string;
  line: number;
  attrs: Map<string, string>;
  /** The button's own text, markup and blocks stripped. */
  text: string;
}

/** Every `<button …>` opening tag, attributes parsed (values keep their quotes / braces stripped). */
function buttonsIn(file: string, src: string): Button[] {
  const out: Button[] = [];
  const re = /<button\b/g;
  for (let m = re.exec(src); m; m = re.exec(src)) {
    let i = m.index + m[0].length;
    let depth = 0;
    let quote: string | null = null;
    for (; i < src.length; i++) {
      const c = src[i];
      if (quote) {
        if (c === quote && src[i - 1] !== '\\') quote = null;
        continue;
      }
      if (depth > 0 && (c === '"' || c === "'" || c === '`')) quote = c;
      else if (depth === 0 && (c === '"' || c === "'")) quote = c;
      else if (c === '{') depth++;
      else if (c === '}') depth--;
      else if (c === '>' && depth === 0) break;
    }
    const raw = src.slice(m.index + m[0].length, i);
    const close = src.indexOf('</button>', i);
    const text = (close < 0 ? '' : src.slice(i + 1, close))
      .replace(/<[^>]*>/g, '').replace(/\{[#:/@][^}]*\}/g, '').replace(/\{'([^']*)'\}/g, '$1').trim();
    out.push({ file, line: src.slice(0, m.index).split('\n').length, attrs: parseAttrs(raw), text });
    re.lastIndex = i;
  }
  return out;
}

function parseAttrs(raw: string): Map<string, string> {
  const attrs = new Map<string, string>();
  let i = 0;
  while (i < raw.length) {
    while (i < raw.length && /\s/.test(raw[i])) i++;
    if (i >= raw.length) break;
    if (raw[i] === '{') {
      const end = matchBrace(raw, i);
      i = end + 1;
      continue;
    }
    const name = /^[^\s=>/]+/.exec(raw.slice(i))?.[0];
    if (!name) {
      i++;
      continue;
    }
    i += name.length;
    if (raw[i] !== '=') {
      attrs.set(name, '');
      continue;
    }
    i++;
    const q = raw[i];
    if (q === '"' || q === "'") {
      const end = raw.indexOf(q, i + 1);
      attrs.set(name, raw.slice(i + 1, end));
      i = end + 1;
    } else if (q === '{') {
      const end = matchBrace(raw, i);
      attrs.set(name, raw.slice(i + 1, end));
      i = end + 1;
    } else {
      const v = /^[^\s>]+/.exec(raw.slice(i))?.[0] ?? '';
      attrs.set(name, v);
      i += v.length;
    }
  }
  return attrs;
}

function matchBrace(s: string, at: number): number {
  let depth = 0;
  let quote: string | null = null;
  for (let i = at; i < s.length; i++) {
    const c = s[i];
    if (quote) {
      if (c === quote && s[i - 1] !== '\\') quote = null;
      continue;
    }
    if (c === '"' || c === "'" || c === '`') quote = c;
    else if (c === '{') depth++;
    else if (c === '}' && --depth === 0) return i;
  }
  return s.length - 1;
}

/** The words a person reads on the button: a static label, or the string literals of an expression. */
function labelsOf(b: Button): string[] {
  return ['aria-label', 'title'].flatMap((a) => {
    const v = b.attrs.get(a);
    if (v === undefined) return [];
    const literals = [...v.matchAll(/(['"`])((?:(?!\1).)*)\1/g)].map((x) => x[2]);
    return literals.length ? literals : [v];
  });
}

/** A control that closes a panel: labelled or reading "Close…", or named a close by its test id or class. */
function isCloseControl(b: Button): boolean {
  if (b.attrs.has('data-panel-close')) return true;
  if (labelsOf(b).some((l) => /^\s*close\b/i.test(l))) return true;
  if (/^close$/i.test(b.text)) return true;
  const testId = b.attrs.get('data-testid') ?? '';
  if (/(^|-)close$/.test(testId)) return true;
  const cls = b.attrs.get('class') ?? '';
  // `close-btn` is also a plain button style (a viewer's Source, Save), so it does not count.
  return /(^|\s)(close|pane-close)(\s|$)/.test(cls);
}

const keyOf = (b: Button) => `${b.file}::${b.attrs.get('data-testid') ?? labelsOf(b)[0] ?? (b.text || `line ${b.line}`)}`;

/** Calls a close must not make on its way out. */
const NOT_A_CLOSE = /\b(dismiss\w*|kill\w*|advance\w*|next\w*|stop\w*|end(Process|Session|Agent)\w*|terminate\w*)\s*\(/i;
/** Words a close's label must not promise. */
const NOT_A_CLOSE_LABEL = /\b(dismiss\w*|ends?|kills?|stops?)\b/i;

/** The body of `function name(...) { ... }` in a component's script, for a handler named by identifier. */
function functionBody(src: string, name: string): string | null {
  const m = new RegExp(`function\\s+${name}\\s*\\([^)]*\\)[^{]*\\{`).exec(src);
  if (!m) return null;
  const start = m.index + m[0].length - 1;
  return src.slice(start, matchBrace(src, start) + 1);
}

const all = Object.entries(sources).flatMap(([path, src]) => buttonsIn(path.replace(/^\/src\//, ''), src)
  .map((b) => ({ b, src })));
const closes = all.filter(({ b }) => isCloseControl(b));

describe('a panel × closes it in one press (panel-close.ts)', () => {
  it('finds the close controls it is about', () => {
    expect(closes.length).toBeGreaterThan(20);
    expect(closes.some(({ b }) => b.file === 'lib/components/NoticeColumn.svelte')).toBe(true);
  });

  it('every close control carries data-panel-close', () => {
    const missing = closes.filter(({ b }) => !b.attrs.has('data-panel-close') && !ALLOWED[keyOf(b)])
      .map(({ b }) => `${b.file}:${b.line} ${keyOf(b)}`);
    expect(missing, 'close buttons written without the rule: route them through panel-close.ts and mark them').toEqual([]);
  });

  it("a close's handler only closes: it never dismisses, advances, or ends work", () => {
    const bad = closes.flatMap(({ b, src }) => {
      if (ALLOWED[keyOf(b)]) return [];
      const handler = b.attrs.get('onclick') ?? '';
      const named = /^\s*([A-Za-z_$][\w$]*)\s*$/.exec(handler)?.[1];
      const body = named ? functionBody(src, named) ?? '' : '';
      const why: string[] = [];
      if (NOT_A_CLOSE.test(handler) || NOT_A_CLOSE.test(body)) why.push(`handler: ${handler.trim()}`);
      const label = labelsOf(b).find((l) => NOT_A_CLOSE_LABEL.test(l));
      if (label) why.push(`label: "${label}"`);
      if (/(^|[^.\w])confirm\s*\(/.test(handler) || /(^|[^.\w])confirm\s*\(/.test(body)) why.push('asks with a bare confirm(): use closePanel');
      return why.length ? [`${b.file}:${b.line} ${keyOf(b)} — ${why.join('; ')}`] : [];
    });
    expect(bad).toEqual([]);
  });

  it('every allowlisted close control still exists', () => {
    const keys = new Set(closes.map(({ b }) => keyOf(b)));
    expect(Object.keys(ALLOWED).filter((k) => !keys.has(k))).toEqual([]);
  });
});

describe('closePanel', () => {
  it('closes at once when nothing is lost, asking nothing', () => {
    let closed = 0;
    const asked: string[] = [];
    expect(closePanel({ close: () => closed++ }, (q) => (asked.push(q), false))).toBe(true);
    expect(closePanel({ close: () => closed++, loses: () => null }, (q) => (asked.push(q), false))).toBe(true);
    expect(closed).toBe(2);
    expect(asked).toEqual([]);
  });

  it('asks once, naming the loss, and closes only on yes', () => {
    let closed = 0;
    const asked: string[] = [];
    expect(closePanel({ close: () => closed++, loses: () => 'the reply you were typing' }, (q) => (asked.push(q), false))).toBe(false);
    expect(closed).toBe(0);
    expect(closePanel({ close: () => closed++, loses: () => 'the reply you were typing' }, (q) => (asked.push(q), true))).toBe(true);
    expect(closed).toBe(1);
    expect(asked).toEqual([lossQuestion('the reply you were typing'), lossQuestion('the reply you were typing')]);
    expect(asked[0]).toContain('the reply you were typing');
  });
});
