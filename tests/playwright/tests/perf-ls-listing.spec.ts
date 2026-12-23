// e2e: windows: drives WSL
import { test, expect, type Page } from "@playwright/test";
import { writeFileSync } from "node:fs";
import { resolve } from "node:path";
import {
  gotoApp,
  gotoAppWithConnection,
  runCommand,
  textarea,
  checkWslFixture,
  getDefaultWslDistro,
} from "../fixtures";

/**
 * `ls` of a large directory, end to end: Enter → the listing's summary says every entry arrived → the block is done.
 *
 * Regression evidence: `ls /tmp` of 2,162 entries in a WSL session took 26.7s (connections.spec.ts "ls /tmp produces
 * rich object rows"). Most of it was ps-bash's `ls` spawning `stat` once per entry; the rest was the row path sending
 * one frame per entry on every hop (now `sm.objects` batches, ObjectRowBatch) and the listing re-converting every row
 * on each flush.
 *
 * A MEASUREMENT: it asserts that every entry arrived, as rich rows, and reports times and the wire's frame counts by
 * type — the `sm:object` count is the regression signal for the per-row path (a batched run shows a handful of
 * `sm:objects` frames and no `sm:object`). Writes `perf-ls-report.{txt,json}` here.
 *
 *   BEAGLE_E2E_PERF=1 tman e2e1 tests/perf-ls-listing.spec.ts
 *
 * Knobs: BEAGLE_E2E_PERF_SIZES (2000,10000), BEAGLE_E2E_PERF_TRANSPORTS (local,wsl), BEAGLE_E2E_PERF_PROFILE=1 (a CPU profile
 * of the page per measurement, its top functions by self time in the report — times then include the profiler).
 */

const SIZES = (process.env.BEAGLE_E2E_PERF_SIZES ?? "2000,10000").split(",").map((s) => Number(s.trim()));
const TRANSPORTS = (process.env.BEAGLE_E2E_PERF_TRANSPORTS ?? "local,wsl").split(",").map((t) => t.trim());
const active = ".desktop-content:not(.hidden) ";
const PROFILE = process.env.BEAGLE_E2E_PERF_PROFILE === "1";

interface CpuNode { id: number; callFrame: { functionName: string; url: string; lineNumber: number }; }
interface CpuProfile { nodes: CpuNode[]; samples?: number[]; timeDeltas?: number[]; }

/** The profile's heaviest functions and files by self time, in ms. */
function summarize(profile: CpuProfile): string[] {
  const byId = new Map(profile.nodes.map((n) => [n.id, n]));
  const fn = new Map<string, number>();
  const file = new Map<string, number>();
  const samples = profile.samples ?? [];
  const deltas = profile.timeDeltas ?? [];
  for (let i = 0; i < samples.length; i++) {
    const n = byId.get(samples[i]);
    if (!n) continue;
    const ms = (deltas[i] ?? 0) / 1000;
    const f = n.callFrame;
    const short = (f.url.split("/").pop() ?? "").split("?")[0] || "(native)";
    const key = `${f.functionName || "(anon)"} ${short}:${f.lineNumber + 1}`;
    fn.set(key, (fn.get(key) ?? 0) + ms);
    file.set(short, (file.get(short) ?? 0) + ms);
  }
  const top = (m: Map<string, number>, k: number) =>
    [...m.entries()].sort((a, b) => b[1] - a[1]).slice(0, k).map(([name, ms]) => `    ${String(Math.round(ms)).padStart(7)}ms  ${name}`);
  return ["  by function (self):", ...top(fn, 30), "  by file (self):", ...top(file, 12)];
}

interface Measure {
  transport: string;
  entries: number;
  /** Enter → the summary reports every entry. */
  rowsMs: number;
  /** Enter → the prompt is idle again. */
  doneMs: number;
  /** Enter → first / last row frame, and the completion frame, as the page's socket received them. Rows that land
   * long before the summary says so are the page's cost; rows that trickle in are the daemon's (or the producer's). */
  firstRowFrameMs: number;
  lastRowFrameMs: number;
  completeFrameMs: number;
  /** Main-thread long tasks (>50ms) between Enter and the summary: what rendering the rows cost the page. */
  longTasks: { n: number; totalMs: number; maxMs: number };
  frames: Record<string, { n: number; bytes: number }>;
  profile?: string[];
}

/** Frame arrival times by type, relative to `t0` (set at Enter). */
interface Wire {
  frames: Record<string, { n: number; bytes: number; firstAt: number; lastAt: number }>;
  t0: number;
}

const results: Measure[] = [];

/** A directory of `n` empty files on the session's own host, made by the session, and the shell moved into it. */
async function makeDirectory(page: Page, n: number): Promise<void> {
  await runCommand(page,
    `$d = Join-Path ([IO.Path]::GetTempPath()) 'beagle-perf-ls-${n}'; ` +
    `if (-not (Test-Path $d)) { $null = New-Item -ItemType Directory $d; ` +
    `foreach ($i in 1..${n}) { [IO.File]::WriteAllText((Join-Path $d ('f{0:D5}.txt' -f $i)), '') } }; ` +
    `Set-Location $d`);
}

/** Collects the page's long tasks into `window.__lsLongTasks` (added before the app loads). */
function instrument() {
  const w = window as unknown as { __lsLongTasks: number[] };
  w.__lsLongTasks = [];
  try {
    new PerformanceObserver((list) => {
      for (const e of list.getEntries()) w.__lsLongTasks.push(e.duration);
    }).observe({ type: "longtask" });
  } catch {
    /* no longtask support: reported as zero */
  }
}

async function measureLs(page: Page, transport: string, n: number, wire: Wire) {
  await makeDirectory(page, n);
  const frames = wire.frames;
  for (const k of Object.keys(frames)) delete frames[k];
  await page.evaluate(() => { (window as unknown as { __lsLongTasks: number[] }).__lsLongTasks.length = 0; });

  const summaries = page.locator(`${active}[data-testid="file-listing-summary"]`);
  const before = await summaries.count();
  const ta = textarea(page);
  await ta.fill("ls");
  const cdp = PROFILE ? await page.context().newCDPSession(page) : null;
  if (cdp) {
    await cdp.send("Profiler.enable");
    await cdp.send("Profiler.setSamplingInterval", { interval: 1000 });
    await cdp.send("Profiler.start");
  }
  const t0 = Date.now();
  wire.t0 = t0;
  await ta.press("Enter");
  // FileListing prints the bare count: `<b>10000</b> files`. Polled with the page's own querySelectorAll: a
  // locator's `:not(...)` runs Playwright's selector engine in JS over every element, on the main thread being
  // measured (about 2 s of a 10,000-row profile).
  await page.waitForFunction(
    ({ sel, at, text }) => (document.querySelectorAll(sel)[at]?.textContent ?? "").includes(text),
    { sel: `${active}[data-testid="file-listing-summary"]`, at: before, text: `${n} files` },
    { timeout: 300_000, polling: 100 },
  );
  const rowsMs = Date.now() - t0;
  const tasks = await page.evaluate(() => (window as unknown as { __lsLongTasks: number[] }).__lsLongTasks.slice());
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, { timeout: 300_000 });
  const doneMs = Date.now() - t0;
  let profile: string[] | undefined;
  if (cdp) {
    const { profile: p } = (await cdp.send("Profiler.stop")) as unknown as { profile: CpuProfile };
    profile = summarize(p);
    await cdp.detach();
  }
  await expect(page.locator(`${active}.error-message`)).toHaveCount(0);
  const rowFrames = frames["sm:objects"] ?? frames["sm:object"];
  results.push({
    transport, entries: n, rowsMs, doneMs,
    firstRowFrameMs: rowFrames?.firstAt ?? -1,
    lastRowFrameMs: rowFrames?.lastAt ?? -1,
    completeFrameMs: frames["sm:complete"]?.lastAt ?? -1,
    longTasks: {
      n: tasks.length,
      totalMs: Math.round(tasks.reduce((a, b) => a + b, 0)),
      maxMs: Math.round(tasks.reduce((a, b) => Math.max(a, b), 0)),
    },
    frames: Object.fromEntries(Object.entries(frames).map(([k, v]) => [k, { n: v.n, bytes: v.bytes }])),
    profile,
  });
}

function report(): string {
  const lines = [
    "ls of a large directory, ms from Enter: first/last row frame and completion frame at the page's socket,",
    "every row listed (summary), prompt idle; page long tasks while listing (n/total/max ms); wire frames by type",
    "",
  ];
  for (const r of results) {
    const wire = Object.entries(r.frames)
      .filter(([t]) => t.startsWith("sm:"))
      .map(([t, s]) => `${t}=${s.n}/${Math.round(s.bytes / 1024)}KB`)
      .join(" ");
    const ms = (v: number) => String(v).padStart(6);
    lines.push(`${r.transport.padEnd(6)} ${String(r.entries).padStart(6)}  rowFrames ${ms(r.firstRowFrameMs)}..${ms(r.lastRowFrameMs)}` +
      `  complete ${ms(r.completeFrameMs)}  listed ${ms(r.rowsMs)}  idle ${ms(r.doneMs)}` +
      `  longtasks ${r.longTasks.n}/${r.longTasks.totalMs}/${r.longTasks.maxMs}  ${wire}`);
    if (r.profile) lines.push(...r.profile);
  }
  return lines.join("\n");
}

test.describe("ls listing performance", () => {
  test.skip(process.env.BEAGLE_E2E_PERF !== "1", "ls benchmark is opt-in: set BEAGLE_E2E_PERF=1 to run it");
  test.setTimeout(1_200_000);

  test.afterAll(() => {
    const text = report();
    // eslint-disable-next-line no-console
    console.log(`\n${text}\n`);
    writeFileSync(resolve("perf-ls-report.txt"), `${text}\n`);
    writeFileSync(resolve("perf-ls-report.json"), JSON.stringify({ at: new Date().toISOString(), results }, null, 2));
  });

  async function run(page: Page, transport: string, open: () => Promise<void>) {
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
    await open();
    for (const n of SIZES) await measureLs(page, transport, n, wire);
  }

  test("local", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("local"), "not in BEAGLE_E2E_PERF_TRANSPORTS");
    await run(page, "local", () => gotoApp(page));
  });

  test("wsl", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("wsl"), "not in BEAGLE_E2E_PERF_TRANSPORTS");
    const distro = (await checkWslFixture()) ? await getDefaultWslDistro() : null;
    test.skip(!distro, "no WSL distro");
    await run(page, "wsl", () => gotoAppWithConnection(page, `wsl://${distro}`));
  });
});
