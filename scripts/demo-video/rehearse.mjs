#!/usr/bin/env node
// Rehearse a segment without recording a video: bring up the demo stack, run a segment module
// against it in a real (headless) Chromium, and save a screenshot at every `d.mark(name)`.
// Iterate here until a segment reads well, then record it with the engine.
//
//   node scripts/demo-video/rehearse.mjs tour/segments/terminals.mjs [more.mjs ...] [--out <dir>]
//
// Needs `--prepare` to have run, and playwright resolvable from the engine checkout
// (PLAYWRIGHT_MODULE=/path/to/node_modules/playwright/index.mjs, else the agnt docs-site copy).
import {spawn} from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {fileURLToPath, pathToFileURL} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const args = process.argv.slice(2);
const outIdx = args.indexOf('--out');
const outDir = path.resolve(outIdx >= 0 ? args.splice(outIdx, 2)[1] : path.join(here, 'out', 'rehearsal'));
const segs = args.map((a) => path.resolve(here, a));
fs.mkdirSync(outDir, {recursive: true});

const pwPath = process.env.PLAYWRIGHT_MODULE
  || path.join(os.homedir(), 'work/core/agnt/docs-site/node_modules/playwright/index.mjs');
const {chromium} = await import(pathToFileURL(pwPath).href);
const port = process.env.BEAGLE_DEMO_FRONTEND_PORT || '5373';
const base = `http://127.0.0.1:${port}/`;

const stack = spawn('node', [path.join(here, 'start-demo-stack.mjs')], {stdio: ['ignore', 'inherit', 'inherit']});
const stop = () => new Promise((r) => { stack.once('exit', r); stack.kill('SIGTERM'); });
try {
  const deadline = Date.now() + 60_000;
  for (;;) {
    const ok = await new Promise((res) => http.get(base, (r) => { r.resume(); res(true); }).on('error', () => res(false)));
    if (ok) break;
    if (Date.now() > deadline) throw new Error('frontend never came up');
    await new Promise((r) => setTimeout(r, 300));
  }
  const browser = await chromium.launch({ignoreDefaultArgs: ['--enable-unsafe-swiftshader'], args: ['--disable-gpu']});
  const viewport = {width: 1440, height: 900};
  for (const seg of segs) {
    const name = path.basename(seg, '.mjs');
    const ctx = await browser.newContext({viewport, colorScheme: 'dark'});
    const page = await ctx.newPage();
    page.on('pageerror', (e) => console.log('  pageerror:', e.message));
    await page.goto(base);
    let n = 0;
    const t0 = Date.now();
    const d = {
      page, env: {UPSTREAM_URL: base}, viewport,
      sleep: (ms) => page.waitForTimeout(ms),
      mark: async (m) => {
        const f = path.join(outDir, `${name}-${String(++n).padStart(2, '0')}-${m.replace(/[^\w-]/g, '_')}.png`);
        await page.screenshot({path: f}).catch((e) => console.log('  screenshot failed', e.message));
        console.log(`  mark ${m} +${((Date.now() - t0) / 1000).toFixed(1)}s -> ${f}`);
      },
    };
    const mod = await import(pathToFileURL(seg).href);
    try {
      await mod.default(d, {});
    } catch (e) {
      console.log(`  ${name} FAILED: ${e.stack || e}`);
      await page.screenshot({path: path.join(outDir, `${name}-FAILED.png`)}).catch(() => {});
    }
    await ctx.close();
  }
  await browser.close();
} finally {
  await stop();
}
