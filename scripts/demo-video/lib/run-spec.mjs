#!/usr/bin/env node
// The demo spec as this run records it: every relative path made absolute and every
// 127.0.0.1:5373 URL moved to this run's frontend port. Writes <demo>/out/run-<port>/demo.json and
// prints that directory, which the engine records into (its out/ holds the takes and the video).
//   node lib/run-spec.mjs <demo-dir> <port>
import fs from 'node:fs';
import path from 'node:path';

const [demoDir, port] = [path.resolve(process.argv[2]), process.argv[3]];
const spec = JSON.parse(fs.readFileSync(path.join(demoDir, 'demo.json'), 'utf8'));
const abs = (p) => (p && !path.isAbsolute(p) ? path.resolve(demoDir, p) : p);
const url = (u) => (typeof u === 'string' ? u.replace(/127\.0\.0\.1:5373\b/g, `127.0.0.1:${port}`) : u);
if (spec.setup) {
  spec.setup.upstream = abs(spec.setup.upstream);
  spec.setup.waitFor = url(spec.setup.waitFor);
}
if (spec.brand?.image) spec.brand.image = abs(spec.brand.image);
for (const s of spec.segments || []) {
  if (s.script) s.script = abs(s.script);
  if (s.url) s.url = url(s.url);
}
const runDir = path.join(demoDir, 'out', `run-${port}`);
fs.mkdirSync(runDir, {recursive: true});
fs.writeFileSync(path.join(runDir, 'demo.json'), JSON.stringify(spec, null, 2));
console.log(runDir);
