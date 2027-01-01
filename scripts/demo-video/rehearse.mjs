#!/usr/bin/env node
// Rehearse a segment without recording a video: bring up the demo stack, run a segment module
// against it in a real (headless) Chromium, and save a screenshot at every `d.mark(name)`.
// Iterate here until a segment reads well, then record it with the engine.
//
//   node scripts/demo-video/rehearse.mjs more-than-one-prompt/segments/tour.mjs [more.mjs ...] [--out <dir>]
//
// Needs `--prepare` to have run, and playwright resolvable from the engine checkout
// (PLAYWRIGHT_MODULE=/path/to/node_modules/playwright/index.mjs, else the agnt docs-site copy).
import {execFileSync, spawn} from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {fileURLToPath, pathToFileURL} from 'node:url';
import {loadSpec} from './lib/spec.mjs';
import {load} from './lib/beagle.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const args = process.argv.slice(2);
const outIdx = args.indexOf('--out');
const outDir = path.resolve(outIdx >= 0 ? args.splice(outIdx, 2)[1] : path.join(here, 'out', 'rehearsal'));
const segs = args.map((a) => path.resolve(here, a));
fs.mkdirSync(outDir, {recursive: true});

// Playwright from the engine checkout fetch-engine.sh provides (or AGNT_ENGINE_DIR / PLAYWRIGHT_MODULE).
const engineDir = process.env.AGNT_ENGINE_DIR
  || execFileSync(path.join(here, 'fetch-engine.sh'), {encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit']}).trim();
const pwPath = process.env.PLAYWRIGHT_MODULE || path.join(engineDir, 'node_modules/playwright/index.mjs');
const {chromium} = await import(pathToFileURL(pwPath).href);
const port = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const base = `http://127.0.0.1:${port}/`;

// One fresh stack per demo directory, as a recording gets: segments of one demo share it (they run in
// one take), segments of different demos never see each other's terminals, notices or desktops.
const groups = new Map();
for (const seg of segs) {
  const dir = path.dirname(path.dirname(seg));
  if (!groups.has(dir)) groups.set(dir, []);
  groups.get(dir).push(seg);
}
for (const [dir, group] of groups) {
  try { await rehearseGroup(group); }
  catch (e) { console.log(`  ${path.basename(dir)} FAILED: ${e.stack || e}`); process.exitCode = 1; }   // the next demo still gets its turn
}

async function rehearseGroup(group) {
// A demo may bring its own upstream (setup.upstream, e.g. one that adds an SSH host around
// start-demo-stack.mjs); rehearse with it so the segments see what they will record against.
const demoDir = path.dirname(path.dirname(group[0]));
const spec = fs.existsSync(path.join(demoDir, 'demo.json')) ? loadSpec(demoDir) : {};
const upstream = spec.setup?.upstream || path.join(here, 'start-demo-stack.mjs');
const stack = spawn('node', [upstream], {stdio: ['ignore', 'inherit', 'inherit']});
const stop = () => new Promise((r) => { if (stack.exitCode !== null) return r(); stack.once('exit', r); stack.kill('SIGTERM'); });
try {
  const deadline = Date.now() + 180_000;
  for (;;) {
    const ok = await new Promise((res) => http.get(base, (r) => { r.resume(); res(true); }).on('error', () => res(false)));
    if (ok) break;
    if (Date.now() > deadline) throw new Error('frontend never came up');
    await new Promise((r) => setTimeout(r, 300));
  }
  const browser = await chromium.launch({ignoreDefaultArgs: ['--enable-unsafe-swiftshader'], args: ['--disable-gpu']});
  for (const seg of group) {
    const name = path.basename(seg, '.mjs');
    // The take's size: the demo's viewport less its caption band, as the engine records it.
    const vp = spec.viewport || {width: 1440, height: 900};
    const viewport = {width: vp.width, height: vp.height - (spec.captionBand || 0)};
    const ctx = await browser.newContext({viewport, colorScheme: 'dark'});
    const page = await ctx.newPage();
    page.on('pageerror', (e) => console.log('  pageerror:', e.message));
    await load(page, base, {timeout: 180_000});   // a cold Vite pre-bundles on the first load
    let n = 0;
    const t0 = Date.now();
    const sayDurs = Object.fromEntries((spec.narration?.segments ?? []).map((s) => [s.id, s.text.replace(/<#[^#]*#>/g, '').length / 14]));
    const d = {
      page, env: {UPSTREAM_URL: base}, viewport, sayDurs,
      sleep: (ms) => page.waitForTimeout(ms),
      // Engine pacing calls, as no-ops or plain waits. There is no voice here, but a line lasts about as long as it
      // takes to say (14 characters a second), so a picture that runs ahead of its sentence shows in a rehearsal.
      say: (id) => {
        const ms = Math.max(1500, Math.round((sayDurs[id] ?? 0) * 1000));
        console.log(`  say ${id} +${((Date.now() - t0) / 1000).toFixed(1)}s for ${(ms / 1000).toFixed(1)}s`);
        const spoken = page.waitForTimeout(ms);
        spoken.catch(() => {});   // a segment that fails mid-line closes the page; its own error is the one to show
        return spoken;
      },
      hold: (_why, ms) => page.waitForTimeout(ms),
      beat: () => {}, sfx: () => {},
      mark: async (m) => {
        const f = path.join(outDir, `${name}-${String(++n).padStart(2, '0')}-${m.replace(/[^\w-]/g, '_')}.png`);
        await page.screenshot({path: f}).catch((e) => console.log('  screenshot failed', e.message));
        console.log(`  mark ${m} +${((Date.now() - t0) / 1000).toFixed(1)}s -> ${f}`);
      },
    };
    const mod = await import(pathToFileURL(seg).href);
    try {
      await mod.default(d, spec.segments?.find((s) => s.script === seg)?.args || {});
    } catch (e) {
      console.log(`  ${name} FAILED: ${e.stack || e}`);
      process.exitCode = 1;
      await page.screenshot({path: path.join(outDir, `${name}-FAILED.png`)}).catch(() => {});
    }
    await ctx.close();
  }
  await browser.close();
} finally {
  await stop();
}
}
console.log(`REHEARSAL host=${os.hostname()} dir=${outDir}`);
