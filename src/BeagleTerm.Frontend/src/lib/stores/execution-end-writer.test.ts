import { describe, it, expect } from 'vitest';

/**
 * One writer for an ending (SPEC 2.5, phase 1c-i).
 *
 * `endTime` was written in fourteen places in five files, and "the command finished" was read off
 * it — although backgrounding sets it while the command still runs. Every ending now goes through
 * `endExecution` / `endedExecution` / `backgroundExecution` in `desktop-shared.ts`, and the turn
 * index's `finished*` is called from exactly the places that learn of an ending. A new site that
 * writes `endTime` by hand, or finishes a turn from somewhere else, would quietly bring back two
 * definitions of "ended"; these two rules fail it, naming the file and line.
 */

const sources = import.meta.glob<string>('/src/**/*.{ts,svelte}', {
  query: '?raw',
  import: 'default',
  eager: true,
});

const isTest = (file: string) => /\.test\.ts$/.test(file);
const SHARED = '/src/lib/stores/desktop-shared.ts';
/** Their `endTime` is a field of the host's own record of a background command or a PowerShell job, not an execution's. */
const HOST_RECORDS = ['/src/lib/stores/background-commands.svelte.ts', '/src/lib/stores/background-jobs.svelte.ts'];

/** Replaces comments (and, with `strings`, string and template contents) by spaces, keeping offsets and newlines. */
function blank(source: string, strings: boolean): string {
  const out = source.split('');
  const wipe = (from: number, to: number) => {
    for (let k = from; k < to; k++) if (out[k] !== '\n') out[k] = ' ';
  };
  let i = 0;
  while (i < source.length) {
    const c = source[i];
    const next = source[i + 1];
    if (c === '/' && next === '/') {
      const end = source.indexOf('\n', i);
      const stop = end === -1 ? source.length : end;
      wipe(i, stop);
      i = stop;
    } else if (c === '/' && next === '*') {
      const end = source.indexOf('*/', i + 2);
      const stop = end === -1 ? source.length : end + 2;
      wipe(i, stop);
      i = stop;
    } else if (c === '\'' || c === '"' || c === '`') {
      let j = i + 1;
      while (j < source.length && source[j] !== c) {
        if (source[j] === '\\') j++;
        else if (c !== '`' && source[j] === '\n') break;
        j++;
      }
      if (strings) wipe(i + 1, j);
      i = j + 1;
    } else {
      i++;
    }
  }
  return out.join('');
}

/** The index of the bracket that closes the one at `open`, in text whose strings and comments are blanked. */
function matching(code: string, open: number): number {
  const pairs: Record<string, string> = { '(': ')', '{': '}', '[': ']' };
  const close = pairs[code[open]];
  let depth = 0;
  for (let k = open; k < code.length; k++) {
    if (code[k] === code[open]) depth++;
    else if (code[k] === close && --depth === 0) return k;
  }
  return code.length;
}

const lineOf = (text: string, index: number) => text.slice(0, index).split('\n').length;

/** The arguments of the three sanctioned writers, blanked: an `endTime` passed to them is the point. */
function blankWriterArguments(code: string): string {
  let out = code;
  for (const m of code.matchAll(/\b(?:endExecution|endedExecution|backgroundExecution)\s*\(/g)) {
    const open = m.index! + m[0].length - 1;
    const close = matching(code, open);
    out = out.slice(0, open + 1) + out.slice(open + 1, close).replace(/[^\n]/g, ' ') + out.slice(close);
  }
  return out;
}

/** Rule 1: nothing but `desktop-shared.ts` writes `endTime`. Returns `file:line` for each write found. */
function endTimeWrites(file: string, source: string): string[] {
  const code = blankWriterArguments(blank(source, true));
  const found = new Set<number>();
  // An assignment: `x.endTime = …` (not `==`).
  for (const m of code.matchAll(/\.endTime\s*=(?!=)/g)) found.add(m.index!);
  // A property in an object literal: `endTime: …` — but not a declaration (`endTime?: Date`, `endTime: Date`).
  for (const m of code.matchAll(/\bendTime\s*(\??)\s*:\s*([A-Za-z_$][\w$]*)?/g)) {
    if (m[1] === '?' || m[2] === 'Date') continue;
    if (code[m.index! - 1] === '.') continue;
    found.add(m.index!);
  }
  // The shorthand `{ …, endTime }` — unless it is a destructuring read (`const { endTime } = e`,
  // `({ endTime }) =>`).
  for (const m of code.matchAll(/[{,]\s*endTime\s*(?=[,}])/g)) {
    const at = m.index! + m[0].indexOf('endTime');
    const closeBrace = code.indexOf('}', at);
    const after = code.slice(closeBrace + 1).trimStart();
    if (/^=(?![=>])/.test(after) || /^\)\s*(?:=>|:)/.test(after)) continue;
    found.add(at);
  }
  return [...found].sort((a, b) => a - b).map((index) => `${file}:${lineOf(source, index)}`);
}

/** Where `turnIndex.finished*` may be called, as region markers per file. */
const FINISH_REGIONS: Record<string, RegExp[]> = {
  '/src/lib/stores/execution-actions.svelte.ts': [/function onSmComplete\s*\(/g, /'sm:exec:complete'/g],
  '/src/lib/stores/desktop.svelte.ts': [/'process:exited'/g],
};

/** The source ranges the markers name: a named function's body, or the `on(…)` call a message name opens. */
function regions(source: string, markers: RegExp[]): Array<[number, number]> {
  const code = blank(source, true);
  const withStrings = blank(source, false);
  const out: Array<[number, number]> = [];
  for (const marker of markers) {
    for (const m of withStrings.matchAll(marker)) {
      if (m[0].startsWith('function')) {
        const body = code.indexOf('{', m.index! + m[0].length);
        out.push([body, matching(code, body)]);
      } else {
        const open = code.lastIndexOf('(', m.index!);
        if (!/\bon\s*(?:<[^()]*>)?\s*\($/.test(code.slice(Math.max(0, open - 200), open + 1))) continue;
        out.push([open, matching(code, open)]);
      }
    }
  }
  return out;
}

/** Rule 2: `turnIndex.finished*` only from desktop-shared and the three completion handlers. */
function strayFinishes(file: string, source: string): string[] {
  if (file === SHARED) return [];
  const code = blank(source, true);
  const allowed = regions(source, FINISH_REGIONS[file] ?? []);
  const out: string[] = [];
  for (const m of code.matchAll(/\bturnIndex\s*\.\s*finished(?:ByWorkKey)?\s*\(/g)) {
    if (allowed.some(([from, to]) => m.index! > from && m.index! < to)) continue;
    out.push(`${file}:${lineOf(source, m.index!)}`);
  }
  return out;
}

describe('execution end writer', () => {
  const production = Object.keys(sources).filter((f) => !isTest(f));
  const scanned = production.filter((f) => /^\/src\/lib\/(stores|utils)\//.test(f) && f !== SHARED);

  it('sees the sources it is guarding', () => {
    expect(production).toContain(SHARED);
    expect(scanned).toContain('/src/lib/stores/execution-actions.svelte.ts');
    expect(scanned).toContain('/src/lib/utils/transcript-restore.ts');
  });

  it('nothing in stores/ or utils/ writes endTime except desktop-shared', () => {
    const executions = scanned.filter((f) => !HOST_RECORDS.includes(f));
    expect(executions.flatMap((f) => endTimeWrites(f, sources[f]))).toEqual([]);
  });

  it('turnIndex.finished* is called only by desktop-shared and the completion handlers', () => {
    expect(production.flatMap((f) => strayFinishes(f, sources[f]))).toEqual([]);
  });

  it('the completion handlers do finish the turn', () => {
    // A guard that matched nothing would pass for the wrong reason.
    const actions = '/src/lib/stores/execution-actions.svelte.ts';
    const desktop = '/src/lib/stores/desktop.svelte.ts';
    const count = (f: string) => [...blank(sources[f], true).matchAll(/\bturnIndex\.finished(?:ByWorkKey)?\(/g)].length;
    expect(count(actions)).toBe(2);
    expect(count(desktop)).toBe(1);
  });
});

describe('the rules catch what they are for', () => {
  it('rule 1 finds an assignment, a literal property and a shorthand, with their lines', () => {
    const src = [
      'function a(e) {',
      '  e.endTime = new Date();',          // 2
      '  const x = { id, endTime: now };',  // 3
      '  const y = { id, endTime };',       // 4
      '  const z = {',
      '    id,',
      '    endTime',                        // 7
      '  };',
      '}',
    ].join('\n');
    expect(endTimeWrites('f.ts', src)).toEqual(['f.ts:2', 'f.ts:3', 'f.ts:4', 'f.ts:7']);
  });

  it('rule 1 leaves reads, declarations, comments, strings and the sanctioned writers alone', () => {
    const src = [
      'interface E { endTime?: Date; other: number }',
      'type F = { endTime: Date };',
      "type P = Pick<Execution, 'endTime'>;",
      '// e.endTime = new Date();',
      '/* const x = { endTime: now }; */',
      "const msg = 'endTime: set';",
      'if (!e.endTime && e.endTime === undefined) {}',
      'const { endTime } = e;',
      'const f = ({ endTime }) => endTime;',
      'endExecution(e, { exit: 1, endTime: new Date(), reason: "complete" });',
      'const g = endedExecution({ id }, { endTime: now, reason: "lost" });',
    ].join('\n');
    expect(endTimeWrites('f.ts', src)).toEqual([]);
  });

  it('rule 2 allows the named handlers and nothing else', () => {
    const allowedFile = '/src/lib/stores/execution-actions.svelte.ts';
    const src = [
      "on<P>('sm:complete', function onSmComplete(payload) {",
      '  turnIndex.finished(payload.executionId, end);',           // allowed
      '});',
      "on<{ executionId?: string }>('sm:exec:complete', (payload) => {",
      '  turnIndex.finished(payload.executionId, end);',           // allowed
      '});',
      "on<P>('sm:output', (payload) => {",
      '  turnIndex.finished(payload.executionId, end);',           // 8: not allowed
      '});',
      "// turnIndex.finished('x', end);",
    ].join('\n');
    expect(strayFinishes(allowedFile, src)).toEqual([`${allowedFile}:8`]);
    expect(strayFinishes('/src/lib/stores/other.ts', "turnIndex.finishedByWorkKey('pty:1', end);"))
      .toEqual(['/src/lib/stores/other.ts:1']);
    expect(strayFinishes(SHARED, "turnIndex.finished('x', end);")).toEqual([]);
  });
});
