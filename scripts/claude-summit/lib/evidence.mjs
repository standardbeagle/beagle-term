// One task on one side: a recording, a numbered screenshot with its text at every point of interest, and a log of
// everything the "user" did (keys, clicks, pastes) with times.
import fs from 'node:fs';
import path from 'node:path';

export async function openEvidence(browser, {out, side, task, url, readText, permissions}) {
  const dir = path.join(out, `task${task}-${side}`);
  fs.rmSync(dir, {recursive: true, force: true});
  fs.mkdirSync(dir, {recursive: true});
  const size = {width: 1440, height: 900};
  const ctx = await browser.newContext({viewport: size, colorScheme: 'dark', recordVideo: {dir, size}, permissions});
  const page = await ctx.newPage();
  page.setDefaultTimeout(30_000);
  let t0 = Date.now();
  const at = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`;
  const log = [`# Task ${task}, ${side}`, ''];
  const counts = {keys: 0, typed: 0, clicks: 0, pastes: 0};
  let n = 0;
  const write = () => fs.writeFileSync(path.join(dir, 'log.md'), log.join('\n') + '\n');
  page.on('pageerror', (e) => log.push(`- ${at()} page error: ${e.message.split('\n')[0]}`));
  await page.goto(url, {waitUntil: 'load', timeout: 180_000});
  const ev = {
    page, dir, counts,
    note(s) { log.push(`- ${at()} ${s}`); write(); },
    /** What came before was preparation: the clock and the totals start again. */
    begin(s) { ev.note(s); t0 = Date.now(); for (const k in counts) counts[k] = 0; },
    did(kind, s, k = 1) { counts[kind] += k; ev.note(`USER ${s}`); },
    async shot(name, {text = true} = {}) {
      const f = `${String(++n).padStart(2, '0')}-${name}`;
      await page.screenshot({path: path.join(dir, `${f}.png`)});
      log.push('', `## ${f} (${at()})`, '');
      if (text) log.push('```text', (await readText(page)).trimEnd(), '```', '');
      write();
      console.log(`  task ${task} ${side}: ${f} ${at()}`);
    },
    async close() {
      log.push('', `Totals: ${counts.keys} key presses, ${counts.typed} characters typed, ${counts.clicks} clicks, ${counts.pastes} pastes, ${at()}`);
      write();
      const video = page.video();
      await ctx.close();
      await video?.saveAs(path.join(dir, 'recording.webm'));
      await video?.delete();
    },
  };
  return ev;
}
