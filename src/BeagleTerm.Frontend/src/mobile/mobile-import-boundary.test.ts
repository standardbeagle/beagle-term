import { describe, it, expect } from 'vitest';
import { posix } from 'node:path';

/**
 * The phone's bundle never loads desktop state (docs/design/web-client/DESIGN.md, "Mobile UI").
 *
 * Desktop restore attaches every PTY with takeover, and the layout stores drive it; a phone that loaded
 * them would claim and resize the user's desktop terminals from across the room. Nothing in the mobile
 * shell calls them today, and this keeps it so: it walks every module `src/mobile/main.ts` can load —
 * static imports and `import()` alike, since a lazy chunk still runs in the phone — and fails on any
 * module on the list below, naming the chain that reached it.
 *
 * And the other way: the desktop entry never reaches `src/mobile`, so the window's startup chunk does not
 * carry the phone.
 */

const sources = import.meta.glob<string>('/src/**/*.{ts,svelte}', {
  query: '?raw',
  import: 'default',
  eager: true
});

/** What a phone must never load, and why it is on the list. */
const FORBIDDEN: Array<[RegExp, string]> = [
  [/^\/src\/lib\/stores\/desktop[^/]*$/, 'desktop state (restore attaches every PTY with takeover)'],
  [/^\/src\/lib\/stores\/layout-[^/]*$/, 'layout commands'],
  [/^\/src\/lib\/stores\/dock\.svelte\.ts$/, 'the dock layout'],
  [/^\/src\/lib\/stores\/session-manager\.svelte\.ts$/, 'sm:connect (a phone never opens a session)'],
  [/^\/src\/lib\/stores\/(pty|process)\.svelte\.ts$/, 'spawning and attaching terminals'],
  [/^\/src\/lib\/stores\/pty-reattach\.ts$/, 'reattaching terminals'],
  [/^\/src\/lib\/stores\/posts\.svelte\.ts$/, 'the window’s post store (reaches desktop state; read post-model.ts)'],
  [/^\/src\/lib\/components\/InlinePtyTerminal\.svelte$/, 'an attached terminal'],
  [/^PKG:@xterm\//, 'the terminal emulator']
];

/** Value imports, re-exports and `import()`: `import type` / `export type` are erased. */
function specifiers(source: string): string[] {
  const out: string[] = [];
  const fromClause = /^\s*(?:import|export)\s+(?!type\b)[^'";]*?\sfrom\s+['"]([^'"]+)['"]/gm;
  const bare = /^\s*import\s+['"]([^'"]+)['"]/gm;
  const dynamic = /\bimport\(\s*['"]([^'"]+)['"]\s*\)/g;
  for (const re of [fromClause, bare, dynamic]) {
    for (const m of source.matchAll(re)) out.push(m[1]);
  }
  return out;
}

function resolve(fromFile: string, spec: string): string | null {
  let base: string;
  if (spec.startsWith('$lib/')) base = '/src/lib/' + spec.slice('$lib/'.length);
  else if (spec.startsWith('.')) base = posix.join(posix.dirname(fromFile), spec);
  else return `PKG:${spec}`;
  for (const candidate of [base, `${base}.ts`, `${base}.svelte.ts`, `${base}/index.ts`]) {
    if (candidate in sources) return candidate;
  }
  return null; // a stylesheet or an asset
}

/** Every module reachable from `entry`, each with the module that first reached it. */
function closure(entry: string): Map<string, string | null> {
  const parent = new Map<string, string | null>([[entry, null]]);
  const queue = [entry];
  while (queue.length) {
    const file = queue.shift()!;
    if (file.startsWith('PKG:')) continue;
    for (const spec of specifiers(sources[file])) {
      const target = resolve(file, spec);
      if (target && !parent.has(target)) {
        parent.set(target, file);
        queue.push(target);
      }
    }
  }
  return parent;
}

function chain(reached: Map<string, string | null>, file: string): string {
  const path = [file];
  for (let p = reached.get(file); p; p = reached.get(p)) path.unshift(p);
  return path.join(' -> ');
}

describe('mobile import boundary', () => {
  const mobile = closure('/src/mobile/main.ts');

  it('walks the phone’s real module graph', () => {
    // The pieces it reuses on purpose: if these vanish from the walk, the walker is broken, not the code clean.
    for (const file of [
      '/src/mobile/MobileApp.svelte',
      '/src/mobile/mobile-inbox.svelte.ts',
      '/src/mobile/wire.ts',
      '/src/lib/stores/messages.ts',
      '/src/lib/stores/rpc.ts',
      '/src/lib/stores/post-model.ts',
      '/src/lib/components/plan/NextDays.svelte',
      '/src/lib/stores/backlog.svelte.ts',
      '/src/lib/components/StateRing.svelte',
      '/src/lib/components/rich/RichBody.svelte'
    ]) {
      expect([...mobile.keys()], file).toContain(file);
    }
  });

  it('never loads desktop state, layout, sessions or terminals', () => {
    const offenders = [...mobile.keys()].flatMap((file) =>
      FORBIDDEN.filter(([re]) => re.test(file)).map(([, why]) => `${chain(mobile, file)}  (${why})`)
    );
    expect(offenders).toEqual([]);
  });

  it('catches a forbidden import when there is one', () => {
    // The rule is only as good as its matcher: the desktop entry does load desktop state.
    const desktop = closure('/src/main.ts');
    const hits = [...desktop.keys()].filter((file) => FORBIDDEN.some(([re]) => re.test(file)));
    expect(hits).toContain('/src/lib/stores/desktop.svelte.ts');
  });

  it('shares no module between the service worker and any page', () => {
    // The worker is one classic script (vite.config.ts, serviceWorkerChunkPlugin): a module a page also loads is
    // split into a shared chunk, the worker gets an `import`, and the production build fails. That check only runs
    // in `vite build`, so this catches it where vitest runs.
    const worker = closure('/src/mobile/sw.ts');
    const shared = ['/src/main.ts', '/src/mobile/main.ts', '/src/pair/main.ts'].flatMap((entry) => {
      const page = closure(entry);
      return [...worker.keys()]
        .filter((file) => file !== '/src/mobile/sw.ts' && page.has(file))
        .map((file) => `${chain(page, file)}  (the worker: ${chain(worker, file)})`);
    });
    expect(shared).toEqual([]);
  });

  it('keeps the phone out of the desktop entry', () => {
    const desktop = closure('/src/main.ts');
    const leaks = [...desktop.keys()].filter((file) => file.startsWith('/src/mobile/')).map((file) => chain(desktop, file));
    expect(leaks).toEqual([]);
  });
});
