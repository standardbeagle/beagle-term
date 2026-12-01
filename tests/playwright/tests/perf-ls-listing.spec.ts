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
 * Knobs: BEAGLE_PERF_LS_SIZES (2000,10000), BEAGLE_PERF_TRANSPORTS (local,wsl).
 */

const SIZES = (process.env.BEAGLE_PERF_LS_SIZES ?? "2000,10000").split(",").map((s) => Number(s.trim()));
const TRANSPORTS = (process.env.BEAGLE_PERF_TRANSPORTS ?? "local,wsl").split(",").map((t) => t.trim());
const active = ".desktop-content:not(.hidden) ";

interface Measure {
  transport: string;
  entries: number;
  /** Enter → the summary reports every entry. */
  rowsMs: number;
  /** Enter → the prompt is idle again. */
  doneMs: number;
  frames: Record<string, { n: number; bytes: number }>;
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

async function measureLs(page: Page, transport: string, n: number, frames: Record<string, { n: number; bytes: number }>) {
  await makeDirectory(page, n);
  for (const k of Object.keys(frames)) delete frames[k];

  const summaries = page.locator(`${active}[data-testid="file-listing-summary"]`);
  const before = await summaries.count();
  const ta = textarea(page);
  await ta.fill("ls");
  const t0 = Date.now();
  await ta.press("Enter");
  const summary = summaries.nth(before);
  // FileListing prints the bare count: `<b>10000</b> files`.
  await expect(summary).toContainText(`${n} files`, { timeout: 300_000 });
  const rowsMs = Date.now() - t0;
  await expect(ta).toHaveAttribute("placeholder", /Enter command/, { timeout: 300_000 });
  const doneMs = Date.now() - t0;
  await expect(page.locator(`${active}.error-message`)).toHaveCount(0);
  results.push({ transport, entries: n, rowsMs, doneMs, frames: { ...frames } });
}

function report(): string {
  const lines = ["ls of a large directory (Enter → every row listed / prompt idle)", ""];
  for (const r of results) {
    const wire = Object.entries(r.frames)
      .filter(([t]) => t.startsWith("sm:"))
      .map(([t, s]) => `${t}=${s.n}/${Math.round(s.bytes / 1024)}KB`)
      .join(" ");
    lines.push(`${r.transport.padEnd(6)} ${String(r.entries).padStart(6)} entries  rows ${String(r.rowsMs).padStart(6)}ms` +
      `  done ${String(r.doneMs).padStart(6)}ms  ${wire}`);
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
    const frames: Record<string, { n: number; bytes: number }> = {};
    page.on("websocket", (ws) => {
      ws.on("framereceived", ({ payload }) => {
        const text = typeof payload === "string" ? payload : payload.toString("utf8");
        const type = /"type"\s*:\s*"([^"]+)"/.exec(text.slice(0, 200))?.[1] ?? "?";
        const slot = (frames[type] ??= { n: 0, bytes: 0 });
        slot.n++;
        slot.bytes += text.length;
      });
    });
    await open();
    for (const n of SIZES) await measureLs(page, transport, n, frames);
  }

  test("local", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("local"), "not in BEAGLE_PERF_TRANSPORTS");
    await run(page, "local", () => gotoApp(page));
  });

  test("wsl", async ({ page }) => {
    test.skip(!TRANSPORTS.includes("wsl"), "not in BEAGLE_PERF_TRANSPORTS");
    const distro = (await checkWslFixture()) ? await getDefaultWslDistro() : null;
    test.skip(!distro, "no WSL distro");
    await run(page, "wsl", () => gotoAppWithConnection(page, `wsl://${distro}`));
  });
});
