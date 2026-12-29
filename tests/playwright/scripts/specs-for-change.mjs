// Which Linux browser specs a change touches, the ones it says most about first.
//
//   node tests/playwright/scripts/specs-for-change.mjs --base <commit> [--max 12] [--max-minutes <n>] [--json <file>]
//
// Prints the smoke specs and up to --max others, comma separated: what BEAGLE_E2E_SPECS takes. The reasons, and what did
// not fit, go to stderr (and --json), so a run never looks more complete than it was.
//
// A spec is touched when the change edits it, or when it mentions something the change edits. What a changed file has
// that a spec can mention: its data-testids, its wire messages ('sm:connect', 'post.answer') and its own name. A name on
// a changed line says more than one elsewhere in the file, and a name few specs use says more than one many use; a name
// that more than MANY specs use says nothing (every spec opens a page), and the smoke specs are for that.
//
// --max-minutes is the time the job has for its tests. A spec whose own test.setTimeout allows more is not chosen, even
// when the change edits it: cut off, it says nothing, and the specs after it do not run either.
import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

export const SMOKE = ['smoke', 'execute', 'history', 'command-chaining', 'multi-desktop'].map((s) => `${s}.spec.ts`);
const MANY = 12;
const ON_A_CHANGED_LINE = 3;
const LEAST = 0.5;
const SOURCE = /^(src|tools\/bctl|third_party\/XTerm\.NET)\/.*\.(svelte|ts|js|css|cs|go|html)$/;
const TEST_FILE = /(\.test\.ts|_test\.go)$/;

/** What a spec could mention of this text: test ids and wire messages. */
export function namesIn(text) {
  const names = new Set();
  for (const m of text.matchAll(/data-testid=(?:"([\w-]+)"|\{?[`']([\w-]+))/g)) names.add(m[1] ?? m[2]);
  for (const m of text.matchAll(/['"`]([a-z][a-zA-Z]+[:.][a-z][a-zA-Z-]+)['"`]/g)) names.add(m[1]);
  names.delete(undefined);
  return names;
}

/** The part of a file's name a spec would use: NoticeColumn, post-placement, SurfaceStore. Short ones are words, not names. */
export function nameOfFile(path) {
  const n = basename(path).replace(/(\.svelte)?\.[a-z]+$/, '');
  return n.length >= 8 && /[a-z][A-Z]|-|_/.test(n) ? n : null;
}

/** The longest a test of this spec may take, by its own test.setTimeout(<number>). */
function minutesAllowed(text) {
  return Math.max(0, ...[...text.matchAll(/\btest\.setTimeout\(([\d_]+)\)/g)].map((m) => Number(m[1].replaceAll('_', '')) / 60_000));
}

/**
 * changes: [{ path, text, lines }] with the file as it is now and the changed lines' text.
 * specs: { name: text } of the Linux tier. Returns { chosen, leftOut, tooLong }, each [{ spec, score, why }], best first.
 */
export function choose(changes, specs, max, maxMinutes = Infinity) {
  const score = new Map();
  const add = (spec, points, why) => {
    const s = score.get(spec) ?? { spec, score: 0, why: [] };
    s.score += points;
    if (!s.why.includes(why)) s.why.push(why);
    score.set(spec, s);
  };
  const users = new Map();
  const usersOf = (name) => {
    if (!users.has(name)) {
      const whole = new RegExp(`(?<![\\w-])${name.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(?![\\w-])`);
      users.set(name, Object.keys(specs).filter((s) => whole.test(specs[s])));
    }
    return users.get(name);
  };
  // A name counts once, at its best, however many changed files hold it.
  const weight = new Map();
  for (const c of changes) {
    const spec = /^tests\/playwright\/tests\/([^/]+\.spec\.ts)$/.exec(c.path)?.[1];
    if (spec) { if (specs[spec] !== undefined) add(spec, 1000, 'changed itself'); continue; }
    if (!SOURCE.test(c.path) || TEST_FILE.test(c.path)) continue;
    const near = namesIn(c.lines);
    const own = nameOfFile(c.path);
    if (own) near.add(own);
    for (const n of namesIn(c.text)) if (!near.has(n)) weight.set(n, Math.max(weight.get(n) ?? 0, 1));
    for (const n of near) weight.set(n, ON_A_CHANGED_LINE);
  }
  for (const [name, w] of weight) {
    const by = usersOf(name);
    if (!by.length || by.length > MANY) continue;
    for (const s of by) add(s, w / by.length, name);
  }
  const ranked = [...score.values()].filter((s) => !SMOKE.includes(s.spec) && s.score >= LEAST)
    .sort((a, b) => b.score - a.score || a.spec.localeCompare(b.spec));
  const tooLong = ranked.filter((s) => minutesAllowed(specs[s.spec]) > maxMinutes);
  const fits = ranked.filter((s) => !tooLong.includes(s));
  return { chosen: fits.slice(0, max), leftOut: fits.slice(max), tooLong };
}

/** What a reader of the run is told: why each spec was chosen, and what was not run. */
export function reasons({ chosen, leftOut, tooLong }, max) {
  const lines = chosen.map((c) => `  ${c.spec}  ${c.score.toFixed(1)}  ${c.why.slice(0, 5).join(', ')}`);
  if (leftOut.length) lines.push(`not run, over the limit of ${max}: ${leftOut.map((c) => c.spec).join(' ')}`);
  if (tooLong.length) lines.push(`not run, too long for this job: ${tooLong.map((c) => c.spec).join(' ')}`);
  return lines;
}

function main(argv) {
  const arg = (name, fallback) => { const i = argv.indexOf(name); return i < 0 ? fallback : argv[i + 1]; };
  const base = arg('--base');
  const max = Number(arg('--max', '12'));
  const maxMinutes = Number(arg('--max-minutes', 'Infinity'));
  if (!base || !Number.isInteger(max) || max < 0 || !(maxMinutes > 0)) {
    console.error('usage: specs-for-change.mjs --base <commit> [--max n] [--max-minutes n] [--json file]');
    return 2;
  }
  const tests = join(dirname(fileURLToPath(import.meta.url)), '../tests');
  const git = (...a) => execFileSync('git', ['-c', 'core.quotePath=false', ...a], { encoding: 'utf8', maxBuffer: 256 << 20, cwd: join(tests, '../../..') });
  const specs = {};
  for (const f of readdirSync(tests).filter((n) => n.endsWith('.spec.ts'))) {
    const text = readFileSync(join(tests, f), 'utf8');
    if (/^\/\/ e2e: linux\b/.test(text)) specs[f] = text;
  }
  // A file the change removes: a spec may still look for what was in it.
  const removed = new Set(git('diff', '--name-only', '--no-renames', '--diff-filter=D', base, 'HEAD').split('\n'));
  const textOf = (path) => git('show', `${removed.has(path) ? base : 'HEAD'}:${path}`);
  const changes = git('diff', '--name-only', '--no-renames', base, 'HEAD').split('\n').filter(Boolean)
    .filter((p) => SOURCE.test(p) || p.endsWith('.spec.ts'))
    .map((path) => ({
      path,
      text: textOf(path),
      lines: git('diff', '-U0', '--no-renames', base, 'HEAD', '--', path).split('\n').filter((l) => /^[+-](?![+-]{2} )/.test(l)).join('\n')
    }));
  const choice = choose(changes, specs, max, maxMinutes);
  const { chosen } = choice;
  const smoke = SMOKE.filter((s) => specs[s] !== undefined);
  console.error(`${changes.length} changed source or spec file(s); ${smoke.length} smoke spec(s) and ${chosen.length} that the change touches`);
  for (const line of reasons(choice, max)) console.error(line);
  const out = arg('--json');
  if (out) writeFileSync(out, JSON.stringify({ base, smoke, ...choice }, null, 2));
  console.log([...smoke, ...chosen.map((c) => c.spec)].join(','));
  return 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) process.exitCode = main(process.argv.slice(2));
