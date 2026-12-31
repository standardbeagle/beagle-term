// Which Linux browser specs a change touches, the ones it says most about first.
//
//   node tests/playwright/scripts/specs-for-change.mjs --base <commit> [--max 12] [--json <file>]
//     [--max-minutes <n>] [--group <n>] [--times <batches.jsonl of earlier runs>]
//
// Prints the smoke specs and up to --max others, comma separated: what BEAGLE_E2E_SPECS takes. Changed specs come first, the
// shortest first, then the smoke specs, then the rest. The reasons, and what did not fit, go to stderr (and --json), so a run never looks more
// complete than it was.
//
// A spec is touched when the change edits it, or when it mentions something the change edits. What a changed file has
// that a spec can mention: its data-testids, its wire messages ('sm:connect', 'post.answer') and its own name. A name on
// a changed line says more than one elsewhere in the file, and a name few specs use says more than one many use; a name
// that more than MANY specs use says nothing (every spec opens a page), and the smoke specs are for that.
//
// --max-minutes is how long the run may take, build included. A spec whose own test.setTimeout allows more is not chosen, even
// when the change edits it: cut off, it says nothing, and the specs after it do not run either. What the others took in
// earlier runs (--times) must fit too, beside SETUP_SECONDS and GROUP_SECONDS for each --group specs (BEAGLE_E2E_BATCH).
// When the changed specs alone do not fit, those that do are run, and the others are in --json as changedNotRun.
import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

export const SMOKE = ['smoke', 'execute', 'history', 'command-chaining', 'multi-desktop'].map((s) => `${s}.spec.ts`);
const MANY = 12;
const ON_A_CHANGED_LINE = 3;
const LEAST = 0.5;
const CHANGED = 'changed itself';
// Measured on 98 runs of the merge batch's browser job, 29 to 31 Dec 2026. Build, setup and the fixtures' start took up to 3.1
// minutes; one run also had to build the fixtures' images (6 minutes), which this does not cover.
export const SETUP_SECONDS = 210;
// What a group takes beside its tests' own seconds: the backend's start, Playwright's, the hooks.
export const GROUP_SECONDS = 15;
// For a spec no run has measured: 9 of 10 measured ones took less.
export const UNMEASURED_SECONDS = 60;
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
 * The seconds each spec took when it last ran to its end, { name: seconds }, from the lines of any number of batches.jsonl.
 * Only a group that passed counts: a failure or the time limit can end a spec early.
 */
export function measuredSeconds(jsonl) {
  const last = {};
  for (const line of jsonl.split('\n')) {
    let group;
    try { group = JSON.parse(line); } catch { continue; }
    const at = Date.parse(group?.endedAt);
    if (group?.exitCode !== 0 || Number.isNaN(at)) continue;
    for (const [spec, seconds] of Object.entries(group.seconds ?? {})) {
      if (typeof seconds === 'number' && seconds >= 0 && !(last[spec]?.at > at)) last[spec] = { at, seconds };
    }
  }
  return Object.fromEntries(Object.entries(last).map(([spec, { seconds }]) => [spec, seconds]));
}

/** How long a run of these specs is expected to take, build included. */
export function secondsFor(run, group) {
  return SETUP_SECONDS + GROUP_SECONDS * Math.ceil(run.length / group) + run.reduce((sum, s) => sum + s.seconds, 0);
}

/**
 * changes: [{ path, text, lines }] with the file as it is now and the changed lines' text.
 * specs: { name: text } of the Linux tier. measured: { name: seconds }.
 * Returns { run, chosen, leftOut, noTime, tooLong, changedNotRun }, each [{ spec, score, why, seconds, measured }], best first.
 * run is what to run, in its order: chosen, and the smoke specs that the change does not edit.
 */
export function choose(changes, specs, max, { maxMinutes = Infinity, group = 4, measured = {} } = {}) {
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
    if (spec) { if (specs[spec] !== undefined) add(spec, 1000, CHANGED); continue; }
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
  const timed = (s) => ({ ...s, seconds: measured[s.spec] ?? UNMEASURED_SECONDS, measured: measured[s.spec] !== undefined });
  const isChanged = (s) => s.why.includes(CHANGED);
  const ranked = [...score.values()].filter((s) => isChanged(s) || (!SMOKE.includes(s.spec) && s.score >= LEAST))
    .sort((a, b) => b.score - a.score || a.spec.localeCompare(b.spec)).map(timed);
  // The shortest changed spec first: when they do not all fit, that leaves the fewest out.
  const edited = ranked.filter(isChanged).sort((a, b) => a.seconds - b.seconds);
  const smoke = SMOKE.filter((spec) => specs[spec] !== undefined && !ranked.some((s) => s.spec === spec))
    .map((spec) => timed({ spec, score: 0, why: ['smoke'] }));
  const run = [], chosen = [], leftOut = [], noTime = [], tooLong = [];
  for (const s of [...edited, ...smoke, ...ranked.filter((r) => !isChanged(r))]) {
    const isSmoke = smoke.includes(s);
    if (minutesAllowed(specs[s.spec]) > maxMinutes) tooLong.push(s);
    else if (!isSmoke && chosen.length >= max) leftOut.push(s);
    else if (secondsFor([...run, s], group) > maxMinutes * 60) noTime.push(s);   // a shorter one after it may still fit
    else { run.push(s); if (!isSmoke) chosen.push(s); }
  }
  return { run, chosen, leftOut, noTime, tooLong, changedNotRun: edited.filter((s) => !run.includes(s)) };
}

/** What a reader of the run is told: why each spec was chosen, and what was not run. */
export function reasons({ chosen, leftOut, noTime, tooLong, changedNotRun }, max) {
  const time = (s) => `${s.seconds} s${s.measured ? '' : ' assumed'}`;
  const lines = chosen.map((c) => `  ${c.spec}  ${c.score.toFixed(1)}  ${time(c)}  ${c.why.slice(0, 5).join(', ')}`);
  if (changedNotRun.length) lines.push(`CHANGED BUT NOT RUN: ${changedNotRun.map((c) => c.spec).join(' ')}`);
  if (noTime.length) lines.push(`not run, no time left for: ${noTime.map((c) => `${c.spec} (${time(c)})`).join(' ')}`);
  if (leftOut.length) lines.push(`not run, over the limit of ${max}: ${leftOut.map((c) => c.spec).join(' ')}`);
  if (tooLong.length) lines.push(`not run, too long for this job: ${tooLong.map((c) => c.spec).join(' ')}`);
  return lines;
}

function main(argv) {
  const arg = (name, fallback) => { const i = argv.indexOf(name); return i < 0 ? fallback : argv[i + 1]; };
  const base = arg('--base');
  const max = Number(arg('--max', '12'));
  const maxMinutes = Number(arg('--max-minutes', 'Infinity'));
  const group = Number(arg('--group', '4'));
  if (!base || !Number.isInteger(max) || max < 0 || !(maxMinutes > 0) || !Number.isInteger(group) || group < 1) {
    console.error('usage: specs-for-change.mjs --base <commit> [--max n] [--max-minutes n] [--group n] [--times file] [--json file]');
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
  const times = arg('--times');
  const measured = times ? measuredSeconds(readFileSync(times, 'utf8')) : {};
  const choice = choose(changes, specs, max, { maxMinutes, group, measured });
  const { run, chosen } = choice;
  console.error(`${changes.length} changed source or spec file(s); ${run.length - chosen.length} smoke spec(s) and ${chosen.length} that the change touches`);
  const known = Object.keys(specs).filter((s) => measured[s] !== undefined).length;
  console.error(`expected to take ${(secondsFor(run, group) / 60).toFixed(1)} min${Number.isFinite(maxMinutes) ? ` of ${maxMinutes}` : ''}, build and setup included; ` +
    (known ? `earlier runs measured ${known} of ${Object.keys(specs).length} specs, ${UNMEASURED_SECONDS} s assumed for another`
      : `NO EARLIER RUN'S TIMES, ${UNMEASURED_SECONDS} s assumed for each spec`));
  for (const line of reasons(choice, max)) console.error(line);
  const out = arg('--json');
  if (out) writeFileSync(out, JSON.stringify({ base, ...choice }, null, 2));
  console.log(run.map((s) => s.spec).join(','));
  return 0;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) process.exitCode = main(process.argv.slice(2));
