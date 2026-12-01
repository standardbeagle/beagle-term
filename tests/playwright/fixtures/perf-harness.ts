import type { Page } from "@playwright/test";

/**
 * What a perf spec measures besides wall time: the page's main-thread long tasks and the wire's frames by type, both
 * counted from a moment the spec marks (`mark()`, at Enter or at a reload). Shared by the perf-*.spec.ts measurements.
 */
export interface Wire {
  frames: Record<string, { n: number; bytes: number; firstAt: number; lastAt: number }>;
  t0: number;
}

export interface LongTasks { n: number; totalMs: number; maxMs: number }

/** Collects the page's long tasks into `window.__perfLongTasks`. Runs in the page before the app loads. */
function instrument() {
  const w = window as unknown as { __perfLongTasks: number[] };
  w.__perfLongTasks = [];
  try {
    new PerformanceObserver((list) => {
      for (const e of list.getEntries()) w.__perfLongTasks.push(e.duration);
    }).observe({ type: "longtask" });
  } catch {
    /* no longtask support: reported as zero */
  }
}

/** Instruments `page` (call before it navigates) and returns its wire tally. */
export async function attachPerf(page: Page): Promise<Wire> {
  await page.addInitScript(instrument);
  const wire: Wire = { frames: {}, t0: Date.now() };
  page.on("websocket", (ws) => {
    ws.on("framereceived", ({ payload }) => {
      const at = Date.now() - wire.t0;
      const text = typeof payload === "string" ? payload : payload.toString("utf8");
      const type = /"type"\s*:\s*"([^"]+)"/.exec(text.slice(0, 200))?.[1] ?? "?";
      const slot = (wire.frames[type] ??= { n: 0, bytes: 0, firstAt: at, lastAt: at });
      slot.n++;
      slot.bytes += text.length;
      slot.lastAt = at;
    });
  });
  return wire;
}

/** Starts a measurement: clears the wire tally and the long tasks, and sets t0 to now. */
export async function mark(page: Page, wire: Wire): Promise<number> {
  for (const k of Object.keys(wire.frames)) delete wire.frames[k];
  await page.evaluate(() => {
    const w = window as unknown as { __perfLongTasks?: number[] };
    if (w.__perfLongTasks) w.__perfLongTasks.length = 0;
  }).catch(() => undefined);
  wire.t0 = Date.now();
  return wire.t0;
}

export async function longTasks(page: Page): Promise<LongTasks> {
  const tasks = await page.evaluate(() => (window as unknown as { __perfLongTasks?: number[] }).__perfLongTasks?.slice() ?? []);
  return {
    n: tasks.length,
    totalMs: Math.round(tasks.reduce((a, b) => a + b, 0)),
    maxMs: Math.round(tasks.reduce((a, b) => Math.max(a, b), 0)),
  };
}

/** The `sm:`/`process:`/`desktop:` frames as `type=count/KB`, the shape every perf report prints. */
export function wireSummary(wire: Wire): string {
  return Object.entries(wire.frames)
    .filter(([t]) => /^(sm|process|desktop|acp|copilot):/.test(t))
    .map(([t, s]) => `${t}=${s.n}/${Math.round(s.bytes / 1024)}KB`)
    .join(" ");
}

/** Polls the page's own querySelectorAll (a locator's `:not(...)` would run Playwright's selector engine on the
 * main thread being measured) until element `at` of `sel` contains `text`. */
export async function waitForText(page: Page, sel: string, text: string, at: "last" | number = "last", timeout = 300_000) {
  await page.waitForFunction(
    ({ sel, at, text }) => {
      const all = document.querySelectorAll(sel);
      const el = at === "last" ? all[all.length - 1] : all[at];
      return (el?.textContent ?? "").includes(text);
    },
    { sel, at, text },
    { timeout, polling: 100 },
  );
}
