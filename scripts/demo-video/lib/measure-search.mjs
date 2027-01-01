// Measures ways to answer one search request (20 words looked up in a list), for real, and draws the numbers beside the
// terminal as they come:
//   old search   looks through the whole list for each word
//   new search   builds an index (a Map) of the list, then looks the words up; it does so for every request
//   kept index   the same index, built once before the request (only with the argument `kept`)
// Which is faster is measured, never written down here. Every number is the fastest of many runs. It fails when the story its
// film tells is not what it measured: the new search slower at every size and more than twice as slow at the largest, where the
// old search takes over 500 microseconds and the kept index under 5.
// usage: measure-search.mjs <result.json> [kept]
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';

const [out, kept] = process.argv.slice(2);
const sizes = [10, 30, 100, 300, 1000, 3000, 10000, 30000];
const entry = (i) => ({word: `word-${(i * 7919) % 1000003}`, page: i});
const build = (list) => new Map(list.map((e) => [e.word, e]));
const ways = [
  ['old search', (list, words) => words.map((w) => list.find((e) => e.word === w))],
  ['new search', (list, words) => { const m = build(list); return words.map((w) => m.get(w)); }],
  ...(kept ? [['kept index', (_list, words, index) => words.map((w) => index.get(w))]] : []),
];

// One time per way: the ways take turns and each keeps its fastest run, so other work on the machine slows neither alone.
function micros(list, words, index, ms) {
  const best = ways.map(() => Infinity);
  const end = process.hrtime.bigint() + BigInt(ms) * 1_000_000n;
  for (let turns = 0; turns < 25 || process.hrtime.bigint() < end; turns++) ways.forEach(([, fn], k) => {
    const t = process.hrtime.bigint();
    const found = fn(list, words, index);
    best[k] = Math.min(best[k], Number(process.hrtime.bigint() - t) / 1000);
    if (found.some((f) => !f)) throw new Error('a word was not found');
  });
  return best;
}
const show = (us) => (us < 1 ? us.toFixed(2) : us < 10 ? us.toFixed(1) : Math.round(us).toLocaleString('en-US'));
const post = (id, kind, title, data) => execFileSync('bctl', ['surface', 'post', id, '--kind', kind, '--title', title, '--data', '-'],
  {input: JSON.stringify(data), stdio: ['pipe', 'ignore', 'inherit']});

const lists = sizes.map((n) => Array.from({length: n}, (_, i) => entry(i)));
const asked = lists.map((l) => Array.from({length: 20}, (_, i) => l[Math.floor((i * l.length) / 20)].word));
const indexes = lists.map(build);
for (let warm = 0; warm < 2; warm++) lists.forEach((l, i) => micros(l, asked[i], indexes[i], 60));   // compiled before it counts

const rows = [];
sizes.forEach((n, i) => {
  rows.push({n: n.toLocaleString('en-US'), t: micros(lists[i], asked[i], indexes[i], kept ? 400 : 1000)});
  if (i > 1) post('speed', 'chart', 'Time per search', {
    type: 'line', x: {label: 'entries in the list'}, y: {label: 'microseconds'},
    series: ways.map(([name], k) => ({name, points: rows.map((r) => [r.n, Number(r.t[k].toFixed(2))])})),
  });
  // (the chart opens with its third size: one point draws no line)
  console.log(`${rows[i].n.padStart(6)}  ${ways.map(([w], k) => `${w.split(' ')[0]} ${show(rows[i].t[k])}`).join('  ')}`);
});
fs.writeFileSync(out, JSON.stringify({rows}));
if (!rows.every((r) => r.t[1] > r.t[0])) { console.log(`The new search was not slower at every size: ${rows.filter((r) => r.t[1] <= r.t[0]).map((r) => r.n).join(', ')}.`); process.exit(1); }
const [before, now, once] = rows.at(-1).t;
if (!(now > 2 * before)) { console.log('The new search was not twice as slow at the end.'); process.exit(1); }
if (kept && !(before > 500 && once < 5)) { console.log('At the end the old search was not over 500 microseconds, or the kept index not under 5.'); process.exit(1); }   // the voice says both
