/**
 * Demo runner — drives the real app through scripted scenarios and leaves evidence a person can
 * open: one video and trace per scenario, annotated step screenshots, report.html / report.pdf
 * and results.json.
 *
 *   tman demo --all
 *   tman demo --scenario wrong-tab-command --scenario escape-scoped-viewer --headed
 *   tman demo --list
 *
 * It never starts a server or a build. See tools/demo/README.md.
 */
import { chromium } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { ffmpegAvailable, runScenario } from './lib/demo';
import { backendUrl, preflight, probeEnvironment, readGit, readHealth, repoRoot, unmet } from './lib/env';
import * as fx from './lib/fixtures';
import { writeReport } from './lib/report';
import type { Requirement, RunResults, ScenarioResult } from './lib/types';
import { scenarios } from './scenarios';

interface Options {
  scenarioIds: string[];
  all: boolean;
  baseUrl: string;
  out: string | null;
  headed: boolean;
  slowMo: number;
  list: boolean;
  help: boolean;
}

const USAGE = `Usage: tman demo [options]        (or: pwsh scripts/demo.ps1 [options])

  --scenario <id>    run one scenario; repeatable, or comma-separated
  --all              run every scenario
  --list             list scenarios and exit (needs no servers)
  --base-url <url>   frontend URL            (default http://127.0.0.1:5273)
  --out <dir>        output directory        (default demo-results/<timestamp>/)
  --headed           show the browser
  --slowmo <ms>      slow every Playwright action down by <ms>
  --help

Exit code: 0 no scenario failed · 1 a scenario failed · 2 usage or preflight error.`;

function parseArgs(argv: string[]): Options {
  const o: Options = {
    scenarioIds: [], all: false, baseUrl: 'http://127.0.0.1:5273', out: null,
    headed: false, slowMo: 0, list: false, help: false,
  };
  const value = (flag: string, i: number): string => {
    const v = argv[i];
    if (v === undefined || v.startsWith('--')) throw new Error(`${flag} needs a value`);
    return v;
  };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    const [flag, inline] = arg.includes('=') ? [arg.slice(0, arg.indexOf('=')), arg.slice(arg.indexOf('=') + 1)] : [arg, undefined];
    const next = () => inline ?? value(flag, ++i);
    switch (flag) {
      case '--scenario': o.scenarioIds.push(...next().split(',').map((s) => s.trim()).filter(Boolean)); break;
      case '--all': o.all = true; break;
      case '--base-url': o.baseUrl = next().replace(/\/+$/, ''); break;
      case '--out': o.out = next(); break;
      case '--headed': o.headed = true; break;
      case '--slowmo': {
        const ms = Number(next());
        if (!Number.isFinite(ms) || ms < 0) throw new Error('--slowmo needs a non-negative number of milliseconds');
        o.slowMo = ms;
        break;
      }
      case '--list': o.list = true; break;
      case '--help': case '-h': o.help = true; break;
      default: throw new Error(`unknown argument: ${arg}`);
    }
  }
  return o;
}

function timestamp(d = new Date()): string {
  const p = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}${p(d.getMonth() + 1)}${p(d.getDate())}-${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`;
}

function listScenarios(): void {
  const width = Math.max(...scenarios.map((s) => s.id.length));
  for (const s of scenarios) {
    const needs = [...s.requires, ...(s.optional ?? []).map((r) => `${r}?`)].join(',');
    console.log(`${s.id.padEnd(width)}  [${needs}]  ${s.claim}`);
  }
}

function playwrightVersion(): string {
  try {
    return (require('@playwright/test/package.json') as { version: string }).version;
  } catch {
    return 'unknown';
  }
}

export async function main(argv: string[]): Promise<number> {
  let opts: Options;
  try {
    opts = parseArgs(argv);
  } catch (err) {
    console.error(`[demo] ${(err as Error).message}\n\n${USAGE}`);
    return 2;
  }
  if (opts.help) {
    console.log(USAGE);
    return 0;
  }

  const ids = new Set<string>();
  for (const s of scenarios) {
    if (ids.has(s.id)) throw new Error(`duplicate scenario id: ${s.id}`);
    ids.add(s.id);
  }
  if (opts.list) {
    listScenarios();
    return 0;
  }

  const unknown = opts.scenarioIds.filter((id) => !ids.has(id));
  if (unknown.length > 0) {
    console.error(`[demo] unknown scenario id(s): ${unknown.join(', ')}\n`);
    listScenarios();
    return 2;
  }
  const selected = opts.all ? scenarios : scenarios.filter((s) => opts.scenarioIds.includes(s.id));
  if (selected.length === 0) {
    console.error(`[demo] nothing selected — pass --all or --scenario <id>.\n\n${USAGE}\n`);
    listScenarios();
    return 2;
  }

  const ready = await preflight(opts.baseUrl);
  if (!ready.ok) {
    console.error('[demo] cannot start — the app is not running:\n');
    for (const p of ready.problems) console.error(`${p}\n`);
    console.error('[demo] this tool never starts servers itself. Start them, then run it again.');
    return 2;
  }

  const outDir = path.resolve(opts.out ?? path.join(repoRoot, 'demo-results', timestamp()));
  fs.mkdirSync(outDir, { recursive: true });

  const startedAt = new Date();
  const needed = new Set<Requirement>(selected.flatMap((s) => [...s.requires, ...(s.optional ?? [])]));
  console.log(`[demo] probing environment (${[...needed].join(', ')}) …`);
  const environment = await probeEnvironment(needed);
  const health = await readHealth();
  const git = readGit();
  const ffmpeg = ffmpegAvailable();
  const shared = { daemonInstanceId: health.daemonInstanceId };

  console.log(`[demo] ${selected.length} scenario(s) → ${outDir}`);
  console.log(`[demo] commit ${git.commit}${git.dirty ? ' (dirty)' : ''} · ${opts.baseUrl} · backend ${backendUrl()}`);

  const browser = await chromium.launch({ headless: !opts.headed, slowMo: opts.slowMo || undefined });
  const results: ScenarioResult[] = [];
  try {
    for (const scenario of selected) {
      const base = {
        id: scenario.id, title: scenario.title, summary: scenario.summary, claim: scenario.claim,
        requires: scenario.requires, durationMs: 0, steps: [], notes: [], consoleErrors: [],
      };

      const skipReason = unmet(scenario.requires, environment);
      if (skipReason) {
        console.log(`\n[demo] ${scenario.id} — SKIPPED: ${skipReason}`);
        results.push({ ...base, status: 'skipped', reason: skipReason });
        continue;
      }
      // A backend that died under the previous scenario would fail this one for a reason that
      // has nothing to do with it; say so instead of recording a misleading step failure.
      if (!(await fx.backendHealthy(5_000))) {
        console.log(`\n[demo] ${scenario.id} — FAILED: backend stopped answering /health`);
        results.push({
          ...base, status: 'failed',
          error: `the backend at ${backendUrl()} stopped answering /health before this scenario started — not run`,
        });
        continue;
      }

      console.log(`\n[demo] ${scenario.id} — ${scenario.title}`);
      let result: ScenarioResult;
      try {
        result = await runScenario(browser, scenario, environment, {
          outDir, baseUrl: opts.baseUrl, ffmpeg, shared, log: (line) => console.log(line),
        });
      } catch (err) {
        // The harness itself failed (context could not be created, …). Still one scenario's
        // problem, still not a reason to stop the run.
        result = { ...base, status: 'failed', error: `runner error: ${err instanceof Error ? err.stack ?? err.message : String(err)}` };
      }
      console.log(`[demo] ${scenario.id} — ${result.status.toUpperCase()} (${Math.round(result.durationMs / 1000)}s)`);
      results.push(result);
    }
  } finally {
    await browser.close().catch(() => {});
    fs.rmSync(path.join(outDir, '.video-tmp'), { recursive: true, force: true });
  }

  const totals = {
    passed: results.filter((r) => r.status === 'passed').length,
    failed: results.filter((r) => r.status === 'failed').length,
    skipped: results.filter((r) => r.status === 'skipped').length,
  };
  const run: RunResults = {
    run: {
      startedAt: startedAt.toISOString(),
      finishedAt: new Date().toISOString(),
      baseUrl: opts.baseUrl,
      backendUrl: backendUrl(),
      git,
      health: { ...health, daemonInstanceId: shared.daemonInstanceId },
      environment,
      ffmpeg: {
        available: ffmpeg,
        note: ffmpeg
          ? 'webm (Playwright) + mp4 (H.264, faststart) per scenario'
          : 'webm only — ffmpeg is not on PATH, so no mp4 was produced',
      },
      options: { headed: opts.headed, slowMo: opts.slowMo },
      host: { platform: `${process.platform} ${process.arch}`, node: process.version, playwright: playwrightVersion() },
    },
    totals,
    scenarios: results,
  };

  const report = await writeReport(outDir, run);
  console.log(`\n[demo] ${totals.passed} passed · ${totals.failed} failed · ${totals.skipped} skipped`);
  for (const r of results) {
    const why = r.status === 'skipped' ? ` — ${r.reason}` : r.status === 'failed'
      ? ` — ${(r.error ?? r.steps.find((s) => s.status === 'failed')?.error ?? '').split('\n')[0]}` : '';
    console.log(`  ${r.status.toUpperCase().padEnd(7)} ${r.id}${why}`);
  }
  console.log(`[demo] report: ${report.html}`);
  console.log(report.pdf ? `[demo] pdf:    ${report.pdf}` : `[demo] pdf NOT written: ${report.pdfError}`);
  if (totals.passed === 0 && totals.failed === 0) {
    console.log('[demo] every selected scenario was skipped — nothing was verified.');
  }
  return totals.failed > 0 ? 1 : 0;
}
