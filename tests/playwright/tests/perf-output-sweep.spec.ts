// e2e: linux
import { test, expect, type Page } from "@playwright/test";
import { writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { closeAllSessions, runCommand, textarea, waitForSession } from "../fixtures";
import { attachPerf, longTasks, mark, waitForText, wireSummary, type LongTasks, type Wire } from "../fixtures/perf-harness";

/**
 * Output paths other than `ls`, end to end (the perf-ls-listing.spec.ts measurement, applied to the rest): ms from
 * Enter until the last item is on screen and until the prompt is idle, the page's long tasks meanwhile, and the
 * wire's frames by type.
 *
 *   text-N      N lines of string output (`1..N | % { "line $_" }`) — `sm:outputs` batches (was one `sm:output` a line)
 *   text-cap    3x the 10,000-record block cap: past it every flush drops the head of the block
 *   objects-N   N generic objects (ObjectTable, not the file listing)
 *   restore     reload after `ls` of N files: the desktop's timeline comes back through sm:getHistory
 *   blocks      one short command after K earlier blocks vs after none
 *
 * A MEASUREMENT, opt-in: BEAGLE_E2E_PERF=1. Knobs: BEAGLE_E2E_PERF_SCENARIOS (comma list of the names above, default
 * all), BEAGLE_E2E_PERF_N (10000), BEAGLE_E2E_PERF_BLOCKS (300). Writes perf-output-report.{txt,json} here.
 */

const N = Number(process.env.BEAGLE_E2E_PERF_N ?? "10000");
const BLOCKS = Number(process.env.BEAGLE_E2E_PERF_BLOCKS ?? "300");
const SCENARIOS = (process.env.BEAGLE_E2E_PERF_SCENARIOS ?? "text,text-cap,objects,restore,blocks").split(",").map((s) => s.trim());
const active = ".desktop-content:not(.hidden) ";
const lastBlock = `${active}.exec-slot:not(.parked) .execution-block`;

interface Row {
  scenario: string;
  /** Enter (or reload) → the last item is on screen. */
  shownMs: number;
  /** Enter (or reload) → the prompt is idle. */
  idleMs: number;
  longTasks: LongTasks;
  wire: string;
  note?: string;
}

const rows: Row[] = [];

async function measureCommand(page: Page, wire: Wire, scenario: string, command: string, lastText: string, note?: string) {
  const ta = textarea(page);
  await ta.fill(command);
  const t0 = await mark(page, wire);
  await ta.press("Enter");
  await waitForText(page, lastBlock, lastText);
  const shownMs = Date.now() - t0;
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, { timeout: 300_000 });
  const idleMs = Date.now() - t0;
  rows.push({ scenario, shownMs, idleMs, longTasks: await longTasks(page), wire: wireSummary(wire), note });
}

function report(): string {
  const lines = ["Output paths, ms from Enter (restore: from navigation): last item shown, prompt idle; long tasks n/total/max; wire", ""];
  for (const r of rows) {
    lines.push(`${r.scenario.padEnd(14)} shown ${String(r.shownMs).padStart(7)}  idle ${String(r.idleMs).padStart(7)}` +
      `  longtasks ${r.longTasks.n}/${r.longTasks.totalMs}/${r.longTasks.maxMs}  ${r.wire}${r.note ? `  (${r.note})` : ""}`);
  }
  return lines.join("\n");
}

test.describe("output path performance", () => {
  test.skip(process.env.BEAGLE_E2E_PERF !== "1", "output benchmark is opt-in: set BEAGLE_E2E_PERF=1 to run it");
  test.setTimeout(1_800_000);

  test.afterAll(() => {
    const text = report();
    // eslint-disable-next-line no-console
    console.log(`\n${text}\n`);
    writeFileSync(resolve("perf-output-report.txt"), `${text}\n`);
    writeFileSync(resolve("perf-output-report.json"), JSON.stringify({ at: new Date().toISOString(), rows }, null, 2));
  });

  // Each scenario in its own context, so one's blocks and reloads never weigh on another's numbers.
  async function fresh(browser: import("@playwright/test").Browser) {
    await closeAllSessions();
    const ctx = await browser.newContext();
    const page = await ctx.newPage();
    const wire = await attachPerf(page);
    await waitForSession(page, "/?auto-session");
    return { ctx, page, wire };
  }

  test("text output", async ({ browser }) => {
    test.skip(!SCENARIOS.includes("text"), "not in BEAGLE_E2E_PERF_SCENARIOS");
    const { ctx, page, wire } = await fresh(browser);
    try {
      await measureCommand(page, wire, `text-${N}`, `1..${N} | ForEach-Object { "line $_" }`, `line ${N}`);
    } finally { await ctx.close(); }
  });

  test("text output past the block cap", async ({ browser }) => {
    test.skip(!SCENARIOS.includes("text-cap"), "not in BEAGLE_E2E_PERF_SCENARIOS");
    const { ctx, page, wire } = await fresh(browser);
    try {
      await measureCommand(page, wire, "text-cap", `1..30000 | ForEach-Object { "line $_" }`, "line 30000", "30,000 lines, cap 10,000");
    } finally { await ctx.close(); }
  });

  test("generic objects", async ({ browser }) => {
    test.skip(!SCENARIOS.includes("objects"), "not in BEAGLE_E2E_PERF_SCENARIOS");
    const { ctx, page, wire } = await fresh(browser);
    const n = Math.min(N, 5000);
    try {
      // A big table is windowed (only the rows near the viewport are in the DOM), so "shown" is its first row and the
      // last one is proven reachable afterwards by scrolling the output to the end.
      await measureCommand(page, wire, `objects-${n}`,
        `1..${n} | ForEach-Object { [pscustomobject]@{ Id = $_; Name = "item$_"; Size = $_ * 3; Kind = 'perf' } }`, "item1",
        "shown = first row; then scrolled to the end");
      const t1 = Date.now();
      await page.evaluate((sel) => {
        const blocks = document.querySelectorAll(sel);
        let p: HTMLElement | null = blocks[blocks.length - 1] as HTMLElement | null;
        while (p && !/(auto|scroll|overlay)/.test(getComputedStyle(p).overflowY)) p = p.parentElement;
        (p ?? document.scrollingElement as HTMLElement).scrollTop = 1e9;
      }, lastBlock);
      await waitForText(page, lastBlock, `item${n}`, "last", 15_000);
      const row = rows[rows.length - 1];
      row.note = `${row.note ?? ""}; last row ${Date.now() - t1}ms after scrolling to the end`;
    } finally { await ctx.close(); }
  });

  test("restore after a big listing", async ({ browser }) => {
    test.skip(!SCENARIOS.includes("restore"), "not in BEAGLE_E2E_PERF_SCENARIOS");
    const { ctx, page, wire } = await fresh(browser);
    try {
      await runCommand(page,
        `$d = Join-Path ([IO.Path]::GetTempPath()) 'beagle-perf-ls-${N}'; ` +
        `if (-not (Test-Path $d)) { $null = New-Item -ItemType Directory $d; ` +
        `foreach ($i in 1..${N}) { [IO.File]::WriteAllText((Join-Path $d ('f{0:D5}.txt' -f $i)), '') } }; Set-Location $d`);
      await runCommand(page, "Write-Output before-the-listing");
      await measureCommand(page, wire, `ls-${N}`, "ls", `${N} files`);

      // Reload the base URL (no ?auto-session) so the app RESTORES the desktop and its timeline.
      const t0 = await mark(page, wire);
      await page.goto("/");
      const summary = `${active}[data-testid="file-listing-summary"]`;
      let shownMs = -1;
      let note = "";
      try {
        await page.waitForFunction((sel) => document.querySelectorAll(sel).length > 0, summary, { timeout: 120_000, polling: 100 });
        shownMs = Date.now() - t0;
        note = `summary "${(await page.locator(summary).last().textContent())?.trim().replace(/\s+/g, " ")}"`;
      } catch { note = "no listing restored"; }
      await expect(textarea(page)).toHaveAttribute("placeholder", /Enter command/, { timeout: 120_000 });
      const idleMs = Date.now() - t0;
      const earlier = await page.locator(`${active}.execution-block`, { hasText: "before-the-listing" }).count();
      note += earlier ? "; earlier block restored" : "; earlier block NOT restored";
      // The daemon keeps a bounded number of rows per command (BEAGLE_CONSOLE_HISTORY_ROWS), and says so in the block.
      const marked = await page.locator(`${active}.execution-block`, { hasText: "keeps the first" }).count();
      note += marked ? "; truncation marked" : "; no truncation marker";
      rows.push({ scenario: "restore", shownMs, idleMs, longTasks: await longTasks(page), wire: wireSummary(wire), note });
      // Recorded first, then held: a 10,000-row listing used to evict its own Command entry and everything before it,
      // so the reload brought back neither.
      expect(shownMs, "the listing comes back after a reload").toBeGreaterThan(0);
      expect(earlier, "the block before the listing comes back too").toBeGreaterThan(0);
      if (N > 2000) expect(marked, "a listing restored without all its rows says so").toBeGreaterThan(0);
    } finally { await ctx.close(); }
  });

  test("a command after many blocks", async ({ browser }) => {
    test.skip(!SCENARIOS.includes("blocks"), "not in BEAGLE_E2E_PERF_SCENARIOS");
    const { ctx, page, wire } = await fresh(browser);
    try {
      await measureCommand(page, wire, "blocks-0", "Write-Output 'probe-0'; 1..200 | % { \"x$_\" }", "x200");
      for (let i = 0; i < BLOCKS; i++) await runCommand(page, `Write-Output 'block ${i}'`);
      await measureCommand(page, wire, `blocks-${BLOCKS}`, "Write-Output 'probe-1'; 1..200 | % { \"x$_\" }", "x200");
    } finally { await ctx.close(); }
  });
});
