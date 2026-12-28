// The scratch projects: small, invented, and the same for both sides.
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';

export function seedProject(dir) {
  const w = (f, s) => { fs.mkdirSync(path.dirname(path.join(dir, f)), {recursive: true}); fs.writeFileSync(path.join(dir, f), s); };
  w('package.json', JSON.stringify({name: 'paper-planes', version: '0.3.0', type: 'module', scripts: {test: 'node --test'}}, null, 2) + '\n');
  w('README.md', '# paper-planes\n\nA tiny shop for paper planes. `npm test` runs the tests.\n');
  w('src/cart.js', `// A cart is a list of {sku, price, qty}. Prices are in cents.
export function total(items) {
  let sum = 0;
  for (let i = 1; i < items.length; i++) {
    sum += items[i].price * items[i].qty;
  }
  return sum;
}

export function shipping(items) {
  return total(items) > 5000 ? 0 : 499;
}
`);
  w('src/catalog.js', `export const catalog = [
  {sku: 'dart', name: 'Classic dart', price: 300},
  {sku: 'glider', name: 'Long glider', price: 450},
  {sku: 'stunt', name: 'Stunt plane', price: 700},
];
export const find = (sku) => catalog.find((p) => p.sku === sku);
`);
  w('test/cart.test.js', `import test from 'node:test';
import assert from 'node:assert/strict';
import {total, shipping} from '../src/cart.js';

test('total adds every item', () => {
  assert.equal(total([{sku: 'dart', price: 300, qty: 2}, {sku: 'glider', price: 450, qty: 1}]), 1050);
});
test('shipping is free over 50.00', () => {
  assert.equal(shipping([{sku: 'stunt', price: 700, qty: 8}]), 0);
});
`);
  const git = (...a) => execFileSync('git', ['-c', 'user.name=Demo', '-c', 'user.email=demo@example.com', ...a], {cwd: dir, stdio: 'ignore'});
  git('init', '-q', '-b', 'main'); git('add', '.'); git('commit', '-qm', 'Paper planes shop');
  return dir;
}

/** Where Claude Code keeps a directory's sessions. */
export const sessionDir = (cwd) => path.join('/home/demo/.claude/projects', fs.realpathSync(cwd).replace(/[^a-zA-Z0-9]/g, '-'));

/** Moves every timestamp of a session back, so it reads as yesterday's. The conversation itself is real. */
export function backdate(cwd, sessionId, hours = 26) {
  const f = path.join(sessionDir(cwd), `${sessionId}.jsonl`);
  const lines = fs.readFileSync(f, 'utf8').split('\n').filter(Boolean).map((l) => {
    const o = JSON.parse(l);
    if (o.timestamp) o.timestamp = new Date(Date.parse(o.timestamp) - hours * 3600e3).toISOString();
    return JSON.stringify(o);
  });
  fs.writeFileSync(f, lines.join('\n') + '\n');
  const t = Date.now() / 1000 - hours * 3600;
  fs.utimesSync(f, t, t);
}
export const uuid = () => crypto.randomUUID();
