import { chromium } from '@playwright/test';
import * as fs from 'node:fs';
import * as path from 'node:path';
import { pathToFileURL } from 'node:url';
import type { RunResults, ScenarioResult, StepResult } from './types';

const esc = (value: unknown): string =>
  String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');

/** m:ss.s into the scenario's video. */
export function videoTime(ms: number): string {
  const total = Math.max(0, ms) / 1000;
  const minutes = Math.floor(total / 60);
  const seconds = total - minutes * 60;
  return `${minutes}:${seconds.toFixed(1).padStart(4, '0')}`;
}

function duration(ms: number): string {
  const s = Math.round(ms / 1000);
  return s >= 60 ? `${Math.floor(s / 60)}m ${s % 60}s` : `${s}s`;
}

function badge(status: string, extra = ''): string {
  return `<span class="badge ${esc(status)}">${esc(status.toUpperCase())}${extra ? ` · ${esc(extra)}` : ''}</span>`;
}

function dataUri(outDir: string, relative: string | undefined): string | null {
  if (!relative) return null;
  try {
    const bytes = fs.readFileSync(path.join(outDir, relative));
    return `data:image/jpeg;base64,${bytes.toString('base64')}`;
  } catch {
    return null;
  }
}

function stepRow(outDir: string, step: StepResult): string {
  const image = dataUri(outDir, step.screenshot);
  const detail =
    step.status === 'failed' ? `<pre class="error">${esc(step.error)}</pre>`
    : step.status === 'skipped' ? `<div class="reason">Skipped: ${esc(step.reason)}</div>`
    : '';
  return `
  <div class="step ${esc(step.status)}">
    <table class="step-head"><tr>
      <td class="num">${step.index}</td>
      <td class="title">
        <div class="step-title">${esc(step.title)}</div>
        ${step.note ? `<div class="note">${esc(step.note)}</div>` : ''}
      </td>
      <td class="time">${step.status === 'skipped' ? '—' : `${videoTime(step.startedAt)} – ${videoTime(step.endedAt)}`}</td>
      <td class="status">${badge(step.status)}</td>
    </tr></table>
    ${detail}
    ${image ? `<img class="shot" src="${image}" alt="Step ${step.index} screenshot">` : ''}
  </div>`;
}

function scenarioSection(outDir: string, s: ScenarioResult): string {
  const skippedSteps = s.steps.filter((x) => x.status === 'skipped').length;
  const extra = s.status === 'passed' && skippedSteps > 0 ? `${skippedSteps} step(s) skipped` : '';
  const video = s.video
    ? [s.video.webm, s.video.mp4].filter(Boolean).map((f) => `<code>${esc(f)}</code>`).join(' , ') +
      (s.video.mp4Note ? ` <span class="muted">(${esc(s.video.mp4Note)})</span>` : '')
    : '<span class="muted">not recorded</span>';

  return `
<section class="scenario">
  <h2>${esc(s.title)} ${badge(s.status, extra)}</h2>
  <div class="id"><code>${esc(s.id)}</code> · requires ${esc(s.requires.join(', '))} · ${duration(s.durationMs)}</div>
  <p class="claim"><b>Claim.</b> ${esc(s.claim)}</p>
  <p class="summary">${esc(s.summary)}</p>
  ${s.status === 'skipped' ? `<p class="reason"><b>Skipped — not verified.</b> ${esc(s.reason)}</p>` : ''}
  ${s.error ? `<pre class="error">${esc(s.error)}</pre>` : ''}
  ${s.status === 'skipped' ? '' : `<p class="files">Video: ${video}${s.trace ? ` · Trace: <code>${esc(s.trace)}</code>` : ''}</p>`}
  ${s.notes.length ? `<ul class="notes">${s.notes.map((n) => `<li>${esc(n)}</li>`).join('')}</ul>` : ''}
  ${s.steps.map((step) => stepRow(outDir, step)).join('\n')}
  ${s.consoleErrors.length
    ? `<details class="console" open><summary>Browser console errors during this scenario (${s.consoleErrors.length}, informational)</summary><pre>${esc(s.consoleErrors.join('\n'))}</pre></details>`
    : ''}
</section>`;
}

function titlePage(r: RunResults): string {
  const { run, totals } = r;
  const overall = totals.failed > 0 ? 'failed' : totals.passed > 0 ? 'passed' : 'skipped';
  const dirty = run.git.dirty === null ? 'unknown' : run.git.dirty ? 'DIRTY' : 'clean';
  const cap = (c: { available: boolean; reason?: string }, detail?: string) =>
    c.available ? `available${detail ? ` (${esc(detail)})` : ''}` : `unavailable — ${esc(c.reason)}`;
  const capacity = run.health.capacity && typeof run.health.capacity === 'object'
    ? Object.entries(run.health.capacity as Record<string, unknown>).map(([k, v]) => `${k}=${String(v)}`).join(', ')
    : String(run.health.capacity ?? 'no answer');

  const rows: Array<[string, string]> = [
    ['Date', esc(run.startedAt)],
    ['Commit', `<code>${esc(run.git.commit)}</code> on <code>${esc(run.git.branch)}</code> — working tree <b>${dirty}</b>${run.git.note ? ` (${esc(run.git.note)})` : ''}`],
    ['Base URL', `<code>${esc(run.baseUrl)}</code>`],
    ['Backend', `<code>${esc(run.backendUrl)}</code> — /health HTTP ${esc(run.health.status ?? 'no answer')}`],
    ['Session capacity', esc(capacity)],
    ['Daemon instance id', run.health.daemonInstanceId ? `<code>${esc(run.health.daemonInstanceId)}</code>` : '<span class="muted">not reported by /health or any observed backend message</span>'],
    ['Backend version', run.health.version ? `<code>${esc(run.health.version)}</code>` : '<span class="muted">not reported by /health — the commit above is the source built</span>'],
    ['WSL', cap(run.environment.wsl, run.environment.wsl.distro)],
    ['SSH fixture', cap(run.environment.ssh, run.environment.ssh.uri)],
    ['git on host', cap(run.environment.git)],
    ['Video', esc(run.ffmpeg.note)],
    ['Runner', `${esc(run.host.platform)} · node ${esc(run.host.node)} · playwright ${esc(run.host.playwright)}${run.options.headed ? ' · headed' : ''}${run.options.slowMo ? ` · slowmo ${run.options.slowMo}ms` : ''}`],
  ];

  return `
<section class="cover">
  <h1>BeagleTerm demo report</h1>
  <div class="overall">${badge(overall)} <span class="counts">${totals.passed} passed · ${totals.failed} failed · ${totals.skipped} skipped</span></div>
  <table class="facts">${rows.map(([k, v]) => `<tr><th>${k}</th><td>${v}</td></tr>`).join('')}</table>
  <table class="index">
    <tr><th>Scenario</th><th>Claim</th><th>Result</th></tr>
    ${r.scenarios.map((s) => `<tr><td><code>${esc(s.id)}</code></td><td>${esc(s.claim)}</td><td>${badge(s.status)}</td></tr>`).join('')}
  </table>
  <div class="limits">
    <b>How to read this.</b> Each scenario drove the real app in a browser once, on the commit and
    working tree named above. A pass means the asserted behaviour was observed in that run — the
    video and step screenshots are the evidence; it is not a statement about other environments
    or about timing-dependent behaviour on another day. <b>Skipped is not passed</b>: a skipped
    scenario or step was not verified at all. Video timestamps are measured from page creation
    and are accurate to well under a second.
  </div>
</section>`;
}

const CSS = `
*{box-sizing:border-box}
body{font:13px/1.45 "Segoe UI",system-ui,sans-serif;color:#111827;margin:0;padding:24px;background:#fff}
h1{font-size:26px;margin:0 0 8px}
h2{font-size:18px;margin:0 0 4px}
code{font:12px Consolas,monospace;background:#f3f4f6;padding:1px 4px;border-radius:3px}
.muted{color:#6b7280}
.badge{display:inline-block;font-size:11px;font-weight:700;padding:2px 8px;border-radius:10px;vertical-align:middle;color:#fff;letter-spacing:.03em}
.badge.passed{background:#15803d}.badge.failed{background:#b91c1c}.badge.skipped{background:#a16207}
.cover{page-break-after:always}
.overall{font-size:15px;margin:8px 0 16px}.counts{margin-left:8px}
table{border-collapse:collapse;width:100%}
.facts th{text-align:left;width:150px;vertical-align:top;padding:4px 8px 4px 0;color:#374151;font-weight:600}
.facts td{padding:4px 0}
.index{margin-top:18px}
.index th,.index td{border:1px solid #e5e7eb;padding:5px 8px;text-align:left;vertical-align:top}
.index th{background:#f9fafb}
.limits{margin-top:18px;padding:10px 12px;background:#fffbeb;border-left:4px solid #f59e0b;border-radius:4px}
.scenario{page-break-before:always}
.scenario .id{color:#6b7280;margin-bottom:8px}
.claim{margin:6px 0;padding:8px 10px;background:#eff6ff;border-left:4px solid #3b82f6;border-radius:4px}
.summary,.files{margin:6px 0}
.notes{margin:6px 0 10px;padding-left:18px;color:#92400e}
.reason{color:#92400e}
.step{margin:12px 0;border:1px solid #e5e7eb;border-radius:6px;padding:8px;page-break-inside:avoid;break-inside:avoid}
.step.failed{border-color:#fca5a5;background:#fef2f2}
.step.skipped{border-color:#fde68a;background:#fffbeb}
.step-head td{vertical-align:top;padding:2px 6px}
.step-head .num{width:28px;font-weight:700;color:#6b7280}
.step-head .time{width:120px;white-space:nowrap;font:12px Consolas,monospace;color:#374151}
.step-head .status{width:80px;text-align:right}
.step-title{font-weight:600}
.note{color:#4b5563;margin-top:2px}
.shot{display:block;width:100%;margin-top:8px;border:1px solid #d1d5db;border-radius:4px}
pre.error,.console pre{white-space:pre-wrap;word-break:break-word;font:11px/1.4 Consolas,monospace;background:#111827;color:#fecaca;padding:8px;border-radius:4px;margin:8px 0 0}
.console pre{color:#e5e7eb}
.console{margin-top:10px}
@page{size:A4;margin:14mm 12mm}
`;

export function buildReportHtml(outDir: string, results: RunResults): string {
  return `<!doctype html>
<html lang="en"><head><meta charset="utf-8">
<title>BeagleTerm demo report — ${esc(results.run.startedAt)}</title>
<style>${CSS}</style></head>
<body>
${titlePage(results)}
${results.scenarios.map((s) => scenarioSection(outDir, s)).join('\n')}
</body></html>`;
}

/**
 * Writes results.json, report.html (self-contained: inline CSS, screenshots as data URIs) and
 * report.pdf. The PDF is rendered by a dedicated HEADLESS Chromium — `page.pdf()` does not exist
 * in a headed browser, so the scenario browser cannot be reused under `--headed`.
 */
export async function writeReport(outDir: string, results: RunResults): Promise<{ html: string; pdf: string | null; pdfError?: string }> {
  fs.writeFileSync(path.join(outDir, 'results.json'), JSON.stringify(results, null, 2));
  const html = path.join(outDir, 'report.html');
  fs.writeFileSync(html, buildReportHtml(outDir, results));

  const pdf = path.join(outDir, 'report.pdf');
  let browser;
  try {
    browser = await chromium.launch({ headless: true });
    const page = await browser.newPage();
    await page.goto(pathToFileURL(html).href, { waitUntil: 'load' });
    await page.pdf({ path: pdf, format: 'A4', printBackground: true, preferCSSPageSize: true });
    return { html, pdf };
  } catch (err) {
    return { html, pdf: null, pdfError: err instanceof Error ? err.message : String(err) };
  } finally {
    await browser?.close().catch(() => {});
  }
}
