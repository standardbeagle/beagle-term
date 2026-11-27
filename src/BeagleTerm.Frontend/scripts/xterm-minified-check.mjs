// Minifies @xterm/xterm the way `vite build` does (Vite's own esbuild, for the given target), loads the result,
// and asks it the terminal queries programs send at startup. Prints one JSON line: whether each
// write was parsed, what the terminal answered, and any error thrown while parsing.
//
// Run in its own process by xterm-bundle.test.ts: vitest must never load xterm itself (AGENTS.md —
// one test that did deadlocked the suite).
//
//   node scripts/xterm-minified-check.mjs <esbuild target>
import { transformWithEsbuild } from 'vite';
import { readFileSync, writeFileSync, mkdtempSync, rmSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const target = process.argv[2];
if (!target) { console.error('usage: xterm-minified-check.mjs <target>'); process.exit(2); }

const require = createRequire(import.meta.url);
const source = readFileSync(require.resolve('@xterm/xterm/lib/xterm.mjs'), 'utf8');
const { code } = await transformWithEsbuild(source, 'xterm.mjs', { minify: true, format: 'esm', target, loader: 'js' });

const dir = mkdtempSync(join(tmpdir(), 'xterm-min-'));
const errors = [];
process.on('uncaughtException', (e) => errors.push(String(e?.message ?? e)));
try {
  const file = join(dir, 'xterm.min.mjs');
  writeFileSync(file, code);
  const { Terminal } = await import(pathToFileURL(file).href);
  const term = new Terminal({ allowProposedApi: true });
  const replies = [];
  term.onData((d) => replies.push(d));
  const write = (data) => new Promise((res) => {
    const timer = setTimeout(() => res(false), 2000);
    term.write(data, () => { clearTimeout(timer); res(true); });
  });
  // agy's startup queries: DA2, XTVERSION + DA1, DECRQM 2026/2027, OSC 11. Then plain text, which
  // only parses if nothing before it wedged the write queue.
  const parsed = [];
  for (const chunk of ['\x1b[>c', '\x1b[>q\x1b[c', '\x1b[?2026$p\x1b[?2027$p\x1b]11;?\x07', '\x1b[2026$p', 'after'])
    parsed.push(await write(chunk));
  console.log(JSON.stringify({ target, parsed, replies, errors }));
} finally {
  rmSync(dir, { recursive: true, force: true });
}
process.exit(0);
