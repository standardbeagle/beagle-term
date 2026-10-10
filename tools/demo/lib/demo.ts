import { expect } from '@playwright/test';
import type { Browser, BrowserContext, Page } from '@playwright/test';
import { spawnSync } from 'node:child_process';
import * as fs from 'node:fs';
import * as path from 'node:path';
import * as fx from './fixtures';
import type {
  Demo,
  DemoEnvironment,
  Scenario,
  ScenarioResult,
  StepOptions,
  StepResult,
  WsMessage,
  WsTap,
} from './types';

export const VIDEO_SIZE = { width: 1280, height: 720 };
const DEFAULT_SCENARIO_TIMEOUT_MS = 5 * 60_000;
const WS_BUFFER_LIMIT = 20_000;

export interface RunScenarioOptions {
  outDir: string;
  baseUrl: string;
  ffmpeg: boolean;
  /** Filled in from the first backend message that names the daemon instance. */
  shared: { daemonInstanceId: string | null };
  log: (line: string) => void;
}

/** Raised by `demo.step` after it has recorded the failure; ends the scenario. */
class StepFailure extends Error {
  constructor(public readonly stepIndex: number, stepTitle: string, cause: unknown) {
    super(`step ${stepIndex} failed: ${stepTitle}: ${errorText(cause)}`);
  }
}

/** Playwright's expect errors are coloured for a terminal; a report wants the text. */
export function errorText(err: unknown): string {
  const raw = err instanceof Error ? err.message || String(err) : String(err);
  // eslint-disable-next-line no-control-regex
  const plain = raw.replace(/\u001b\[[0-9;]*m/g, '').trim();
  return plain.length > 2_400 ? `${plain.slice(0, 2_400)}\n… (truncated)` : plain;
}

function withTimeout<T>(work: Promise<T>, ms: number, what: string): Promise<T> {
  let timer: NodeJS.Timeout;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error(`${what} did not finish within ${ms}ms`)), ms);
  });
  return Promise.race([work, timeout]).finally(() => clearTimeout(timer));
}

// ── Caption banner ───────────────────────────────────────────────────────────────────────────

interface BannerState {
  scenario: string;
  step: string;
  status: 'idle' | 'running' | 'passed' | 'failed';
  caption: string;
}

/**
 * Draws (or removes) the banner. Runs IN THE PAGE. The element is appended to <html>, outside the
 * app's root, with pointer-events off: it is in the video and the screenshots, and it cannot be
 * clicked, focused, or matched by any `.desktop-content` locator.
 */
function renderBanner(state: BannerState | null): void {
  const id = '__beagle_demo_banner';
  let el = document.getElementById(id);
  if (!state) {
    el?.remove();
    return;
  }
  if (!el) {
    el = document.createElement('div');
    el.id = id;
    el.setAttribute('aria-hidden', 'true');
    el.style.cssText = [
      'position:fixed', 'top:8px', 'right:8px', 'max-width:46%', 'z-index:2147483647',
      'pointer-events:none', 'font:13px/1.35 system-ui,Segoe UI,sans-serif', 'color:#fff',
      'background:rgba(17,24,39,.92)', 'border-radius:8px', 'padding:8px 12px',
      'box-shadow:0 4px 16px rgba(0,0,0,.45)', 'border-left:5px solid #64748b',
    ].join(';');
    document.documentElement.appendChild(el);
  }
  const colour = { idle: '#64748b', running: '#3b82f6', passed: '#22c55e', failed: '#ef4444' }[state.status];
  const mark = { idle: '', running: '▶ ', passed: '✓ ', failed: '✗ ' }[state.status];
  el.style.borderLeftColor = colour;
  el.replaceChildren();
  const line = (text: string, css: string) => {
    if (!text) return;
    const div = document.createElement('div');
    div.style.cssText = css;
    div.textContent = text;
    el!.appendChild(div);
  };
  line(state.scenario, 'font-size:11px;opacity:.7;text-transform:uppercase;letter-spacing:.04em');
  line(mark + state.step, `font-weight:600;color:${state.status === 'failed' ? '#fca5a5' : '#fff'}`);
  line(state.caption, 'margin-top:3px;font-size:14px;color:#fde68a');
}

// ── WebSocket tap ────────────────────────────────────────────────────────────────────────────

interface Waiter {
  match: (m: WsMessage) => boolean;
  resolve: (m: WsMessage) => void;
}

function createWsTap(page: Page, now: () => number, shared: RunScenarioOptions['shared']) {
  const messages: WsMessage[] = [];
  let dropped = 0; // messages trimmed off the front; keeps `mark()` cursors absolute
  const waiters = new Set<Waiter>();

  const record = (dir: WsMessage['dir'], raw: string | Buffer) => {
    const text = typeof raw === 'string' ? raw : raw.toString('utf8');
    if (!shared.daemonInstanceId) {
      const m = /"daemonInstanceId"\s*:\s*"([^"]+)"/i.exec(text);
      if (m) shared.daemonInstanceId = m[1];
    }
    let parsed: { type?: unknown; payload?: unknown };
    try {
      parsed = JSON.parse(text);
    } catch {
      return;
    }
    if (typeof parsed?.type !== 'string') return;
    const message: WsMessage = {
      dir,
      type: parsed.type,
      payload: (parsed.payload && typeof parsed.payload === 'object' ? parsed.payload : {}) as Record<string, unknown>,
      at: now(),
    };
    messages.push(message);
    if (messages.length > WS_BUFFER_LIMIT) {
      messages.shift();
      dropped++;
    }
    for (const waiter of [...waiters]) {
      if (!waiter.match(message)) continue;
      waiters.delete(waiter);
      waiter.resolve(message);
    }
  };

  // The app's backend socket is `<origin>/ws` (messages.ts getWebSocketUrl); Vite's HMR socket
  // is a different URL and is ignored.
  page.on('websocket', (ws) => {
    if (!/\/ws(\?.*)?$/.test(ws.url())) return;
    ws.on('framesent', (frame) => record('sent', frame.payload));
    ws.on('framereceived', (frame) => record('received', frame.payload));
  });

  const tap: WsTap = {
    mark: () => dropped + messages.length,
    all: () => messages,
    waitFor(match, opts = {}) {
      const { dir, since = 0, timeoutMs = 15_000 } = opts;
      const test = (m: WsMessage) =>
        (!dir || m.dir === dir) && (typeof match === 'string' ? m.type === match : match(m));
      const seen = messages.slice(Math.max(0, since - dropped)).find(test);
      if (seen) return Promise.resolve(seen);
      return new Promise<WsMessage>((resolve, reject) => {
        const waiter: Waiter = {
          match: test,
          resolve: (m) => {
            clearTimeout(timer);
            resolve(m);
          },
        };
        const timer = setTimeout(() => {
          waiters.delete(waiter);
          const what = typeof match === 'string' ? `"${match}"` : 'a matching message';
          reject(new Error(`no ${dir ?? ''} ${what} on the backend socket within ${timeoutMs}ms`.replace('  ', ' ')));
        }, timeoutMs);
        waiters.add(waiter);
      });
    },
  };
  return tap;
}

// ── ffmpeg ───────────────────────────────────────────────────────────────────────────────────

export function ffmpegAvailable(): boolean {
  try {
    return spawnSync('ffmpeg', ['-version'], { stdio: 'ignore', timeout: 10_000 }).status === 0;
  } catch {
    return false;
  }
}

function transcodeToMp4(webm: string, mp4: string): string | null {
  const result = spawnSync(
    'ffmpeg',
    ['-y', '-loglevel', 'error', '-i', webm, '-c:v', 'libx264', '-preset', 'veryfast',
      '-pix_fmt', 'yuv420p', '-movflags', '+faststart', '-an', mp4],
    { encoding: 'utf8', timeout: 5 * 60_000 }
  );
  if (result.status === 0 && fs.existsSync(mp4)) return null;
  return (result.stderr || result.error?.message || `ffmpeg exited ${result.status}`).trim().slice(0, 400);
}

// ── Scenario execution ───────────────────────────────────────────────────────────────────────

export async function runScenario(
  browser: Browser,
  scenario: Scenario,
  env: DemoEnvironment,
  opts: RunScenarioOptions
): Promise<ScenarioResult> {
  const { outDir, baseUrl, log } = opts;
  const started = Date.now();
  const result: ScenarioResult = {
    id: scenario.id,
    title: scenario.title,
    summary: scenario.summary,
    claim: scenario.claim,
    requires: scenario.requires,
    status: 'passed',
    durationMs: 0,
    steps: [],
    notes: [],
    consoleErrors: [],
  };

  const videoTmp = path.join(outDir, '.video-tmp', scenario.id);
  const stepsDir = path.join(outDir, 'steps');
  fs.mkdirSync(videoTmp, { recursive: true });
  fs.mkdirSync(stepsDir, { recursive: true });

  const context: BrowserContext = await browser.newContext({
    baseURL: baseUrl,
    viewport: VIDEO_SIZE,
    recordVideo: { dir: videoTmp, size: VIDEO_SIZE },
  });
  // Explicit, so no action can wait forever whatever the library default is: every wait in a
  // scenario is bounded by its own timeout, this one, or the scenario budget.
  context.setDefaultTimeout(30_000);
  context.setDefaultNavigationTimeout(60_000);
  await context.tracing.start({ screenshots: true, snapshots: true });

  // Recording starts with the page, so this is t=0 for every step timestamp (to within the
  // few ms it takes the page to open).
  const videoStart = Date.now();
  const now = () => Date.now() - videoStart;
  const page = await context.newPage();
  const video = page.video();
  const ws = createWsTap(page, now, opts.shared);

  page.on('console', (msg) => {
    if (msg.type() !== 'error') return;
    const text = msg.text();
    // The noise every spec in this repo filters (connect-restore-robustness.spec.ts).
    if (/WebSocket|ResizeObserver|Failed to load resource/.test(text)) return;
    if (result.consoleErrors.length < 50) result.consoleErrors.push(text.slice(0, 500));
  });

  const banner: BannerState = { scenario: scenario.title, step: '', status: 'idle', caption: '' };
  let bannerOn = true;
  const applyBanner = async () => {
    await page.evaluate(renderBanner, bannerOn ? banner : null).catch(() => {});
  };
  // A navigation discards the element; put it back so the video stays captioned across reloads.
  page.on('load', () => void applyBanner());

  const cleanups: Array<() => Promise<void> | void> = [];
  type InFlight = { index: number; title: string; note?: string; startedAt: number };
  // Cast, not annotated: it is reassigned inside closures, which control-flow narrowing ignores.
  let inFlight = null as InFlight | null;

  const capture = async (index: number): Promise<string | undefined> => {
    const name = `${scenario.id}-${String(index).padStart(2, '0')}.jpg`;
    try {
      await page.screenshot({ path: path.join(stepsDir, name), type: 'jpeg', quality: 82, timeout: 10_000 });
      return `steps/${name}`;
    } catch {
      return undefined;
    }
  };

  const demo: Demo = {
    page,
    context,
    expect,
    fx,
    env,
    baseUrl,
    ws,

    async step(title: string, body: () => Promise<void>, stepOpts: StepOptions = {}) {
      const index = result.steps.length + 1;
      const startedAt = now();
      inFlight = { index, title, note: stepOpts.note, startedAt };
      log(`    ${index}. ${title}`);
      banner.step = `Step ${index}: ${title}`;
      banner.status = 'running';
      await applyBanner();

      let failure: unknown;
      try {
        await body();
      } catch (err) {
        failure = err ?? new Error('step threw a non-error value');
      }
      if (inFlight?.index !== index) return; // the scenario timed out and recorded this step

      banner.status = failure ? 'failed' : 'passed';
      await applyBanner();
      const record: StepResult = {
        index,
        title,
        note: stepOpts.note,
        status: failure ? 'failed' : 'passed',
        startedAt,
        endedAt: now(),
        error: failure ? errorText(failure) : undefined,
        screenshot: await capture(index),
      };
      result.steps.push(record);
      inFlight = null;
      if (failure) {
        log(`       FAILED: ${record.error?.split('\n')[0]}`);
        throw new StepFailure(index, title, failure);
      }
    },

    skipStep(title: string, reason: string, stepOpts: StepOptions = {}) {
      const index = result.steps.length + 1;
      log(`    ${index}. ${title} — SKIPPED: ${reason}`);
      result.steps.push({
        index, title, note: stepOpts.note, status: 'skipped', reason, startedAt: now(), endedAt: now(),
      });
    },

    async caption(text: string) {
      banner.caption = text;
      await applyBanner();
    },

    async pause(ms: number) {
      await page.waitForTimeout(ms);
    },

    note(text: string) {
      result.notes.push(text);
    },

    onCleanup(fn) {
      cleanups.push(fn);
    },

    async openLocal() {
      await fx.closeAllSessions();
      await fx.waitForSession(page, '/?auto-session');
      await fx.resetAppState(page);
    },

    async openRemote(uri: string) {
      await fx.closeAllSessions();
      await fx.waitForSession(page, `/?auto-session=${encodeURIComponent(uri)}`);
    },

    async reloadForRestore() {
      await page.goto('/');
      await expect(fx.tabs(page), 'no desktop tab was restored after the reload')
        .not.toHaveCount(0, { timeout: 45_000 });
    },
  };

  const budget = scenario.timeoutMs ?? DEFAULT_SCENARIO_TIMEOUT_MS;
  const work = scenario.run(demo);
  work.catch(() => {}); // a late rejection after a timeout must not become an unhandled one
  try {
    await withTimeout(work, budget, `scenario "${scenario.id}"`);
  } catch (err) {
    result.status = 'failed';
    if (err instanceof StepFailure) {
      // already recorded on the step
    } else if (inFlight) {
      // Timed out mid-step: record the step the scenario was stuck in.
      const stuck: InFlight = inFlight;
      inFlight = null;
      banner.status = 'failed';
      await applyBanner();
      result.steps.push({
        index: stuck.index, title: stuck.title, note: stuck.note, status: 'failed',
        startedAt: stuck.startedAt, endedAt: now(), error: errorText(err),
        screenshot: await capture(stuck.index),
      });
    } else {
      result.error = errorText(err);
      log(`    ERROR outside a step: ${result.error.split('\n')[0]}`);
    }
  }
  // A scenario that asserted nothing proved nothing.
  if (result.status === 'passed' && !result.steps.some((s) => s.status === 'passed')) {
    result.status = 'failed';
    result.error = 'the scenario recorded no passed step — nothing was demonstrated';
  }

  // ── Teardown: never lets a cleanup failure change the verdict, never hangs the run ──────────
  for (const fn of cleanups.reverse()) {
    await withTimeout(Promise.resolve().then(fn), 30_000, 'scenario cleanup').catch((e) =>
      log(`    cleanup: ${errorText(e).split('\n')[0]}`)
    );
  }
  bannerOn = false;
  await applyBanner();
  await withTimeout(fx.closeAllSessions(), 10_000, 'closeAllSessions').catch(() => {});

  const tracePath = path.join(outDir, `${scenario.id}.trace.zip`);
  await withTimeout(context.tracing.stop({ path: tracePath }), 60_000, 'trace save')
    .then(() => { result.trace = path.basename(tracePath); })
    .catch((e) => log(`    trace not saved: ${errorText(e).split('\n')[0]}`));
  await withTimeout(context.close(), 60_000, 'context close').catch(() => {});

  if (video) {
    const webm = path.join(outDir, `${scenario.id}.webm`);
    try {
      await withTimeout(video.saveAs(webm), 60_000, 'video save');
      result.video = { webm: path.basename(webm) };
      if (opts.ffmpeg) {
        const mp4 = path.join(outDir, `${scenario.id}.mp4`);
        const problem = transcodeToMp4(webm, mp4);
        if (problem) result.video.mp4Note = `mp4 transcode failed: ${problem}`;
        else result.video.mp4 = path.basename(mp4);
      } else {
        result.video.mp4Note = 'ffmpeg not on PATH — webm only';
      }
    } catch (e) {
      log(`    video not saved: ${errorText(e).split('\n')[0]}`);
    }
  }
  fs.rmSync(videoTmp, { recursive: true, force: true });

  result.durationMs = Date.now() - started;
  return result;
}
