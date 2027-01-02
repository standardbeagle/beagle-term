#!/usr/bin/env node
// The demo spec as this run records it: house.json and demo.json merged (lib/spec.mjs), and every
// 127.0.0.1:5373 URL moved to this run's frontend port, and the poster's time in it, chosen as
// finish.sh does. Writes <demo>/out/run-<port>/demo.json and prints that directory, which the engine
// records into (its out/ holds the takes and the video).
//   node lib/run-spec.mjs <demo-dir> <port>
import fs from 'node:fs';
import path from 'node:path';
import {loadSpec} from './spec.mjs';

const [demoDir, port] = [path.resolve(process.argv[2]), process.argv[3]];
const spec = loadSpec(demoDir);
const url = (u) => (typeof u === 'string' ? u.replace(/127\.0\.0\.1:5373\b/g, `127.0.0.1:${port}`) : u);
if (spec.setup) spec.setup.waitFor = url(spec.setup.waitFor);
for (const s of spec.segments || []) if (s.url) s.url = url(s.url);
spec.poster = Number(process.env.POSTER_AT || (spec.poster ?? 6));
const runDir = path.join(demoDir, 'out', `run-${port}`);
fs.mkdirSync(runDir, {recursive: true});
fs.writeFileSync(path.join(runDir, 'demo.json'), JSON.stringify(spec, null, 2));
console.log(runDir);
