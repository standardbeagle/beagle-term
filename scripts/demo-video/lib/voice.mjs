#!/usr/bin/env node
// Speak a demo's narration into its voice cache, and print how long each line is. Runs where the key
// is (fleet.sh calls it before it ships the checkout), so a runner gets the sound and never the key:
//   beaglectl secret run MINIMAX_AUTH_TOKEN -- node scripts/demo-video/lib/voice.mjs <demo>
// The cache is keyed on the words and every voice setting: an unchanged line keeps its approved read.
// Delete out/voice/<demo>/ for a fresh one.
import {execFileSync} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath, pathToFileURL} from 'node:url';
import {loadSpec} from './spec.mjs';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const demo = process.argv[2];
if (!demo) { console.error('usage: voice.mjs <demo-dir>'); process.exit(2); }
process.env.MINIMAX_API_KEY ||= process.env.MINIMAX_AUTH_TOKEN || '';

const engine = execFileSync(path.join(root, 'fetch-engine.sh'), ['--source'], {encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit']}).trim();
const {synthNarration} = await import(pathToFileURL(path.join(engine, 'engine/lib/narration.mjs')).href);
const spec = loadSpec(path.join(root, demo));
const workDir = path.join(root, 'out', 'voice', demo);
fs.mkdirSync(workDir, {recursive: true});
const seconds = synthNarration(spec, workDir);
for (const {id, text} of spec.narration.segments) console.log(`${id.padEnd(10)} ${seconds[id].toFixed(2).padStart(6)}s  ${text}`);
console.log(`[voice] ${demo}: ${spec.narration.segments.length} lines, ${Object.values(seconds).reduce((a, b) => a + b, 0).toFixed(1)}s spoken`);
