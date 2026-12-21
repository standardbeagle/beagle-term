import { test, expect, type Page, type CDPSession } from "@playwright/test";
import { writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { addDesktop, closeAllSessions, textarea, waitForSession } from "../fixtures";

/**
 * What an open Claude panel costs the page while nothing happens. The user's measurement: BeagleTerm with a
 * plain `claude` terminal ~0.4% CPU, with Claude panels open ~12% — the panels kept the page drawing.
 *
 * With 0, 1 and 3 `/claude` panels (one per desktop; the mock CLI, BEAGLE_CLAUDE_PATH), each after a turn that
 * streamed paragraphs and reported a rate-limit window (`/stream`, as the real CLI's subscription report does):
 * the page's own work over 10 s of quiet — script, style, layout, task time and counts from CDP
 * `Performance.getMetrics` (which adds no frames of its own) — and the CSS animations still running.
 * A quiet page has no running loop and does next to no work.
 *
 * A MEASUREMENT, opt-in: BEAGLE_E2E_PERF=1. Writes perf-idle-chats-report.{txt,json} here. The assertion is the
 * one that does not depend on the machine: nothing loops forever.
 */

const active = ".desktop-content:not(.hidden) ";
const QUIET_MS = 10_000;

type Metrics = Record<string, number>;
interface Row { panels: number; phase: string; perSecond: Metrics; animations: string[] }

async function metrics(cdp: CDPSession): Promise<Metrics> {
  const { metrics } = await cdp.send("Performance.getMetrics");
  return Object.fromEntries(metrics.map((m: { name: string; value: number }) => [m.name, m.value]));
}

async function runningLoops(page: Page): Promise<string[]> {
  return page.evaluate(() =>
    document.getAnimations()
      .filter((a) => a.playState === "running" && a.effect?.getTiming().iterations === Infinity)
      .map((a) => {
        const t = (a.effect as KeyframeEffect | null)?.target as Element | null;
        const name = (a as CSSAnimation).animationName ?? "animation";
        return `${name} on ${t ? `${t.tagName.toLowerCase()}.${[...t.classList].slice(0, 2).join(".")}` : "?"}`;
      }));
}

async function quiet(page: Page, cdp: CDPSession, panels: number, phase: string): Promise<Row> {
  const a = await metrics(cdp);
  await page.waitForTimeout(QUIET_MS);
  const b = await metrics(cdp);
  const per = (k: string, scale = 1) => Math.round(((b[k] - a[k]) * scale * 1000 * 1000) / QUIET_MS) / 1000;
  return {
    panels, phase,
    perSecond: {
      taskMs: per("TaskDuration", 1000), scriptMs: per("ScriptDuration", 1000), layoutMs: per("LayoutDuration", 1000),
      styleMs: per("RecalcStyleDuration", 1000), layouts: per("LayoutCount"), styles: per("RecalcStyleCount"),
    },
    animations: await runningLoops(page),
  };
}

async function openClaude(page: Page): Promise<void> {
  await textarea(page).fill("/claude");
  await textarea(page).press("Enter");
  const input = page.locator(`${active}.claude-layer .ai-chat .input-area textarea`);
  await expect(input).toBeEnabled({ timeout: 30_000 });
  await input.fill("/stream 12 150");
  await input.press("Enter");
  await expect(page.locator(`${active}.claude-layer .ai-chat .messages`)).toContainText("Stream: done", { timeout: 30_000 });
}

test("an idle Claude panel costs the page nothing between events", async ({ browser }) => {
  test.skip(!process.env.BEAGLE_E2E_PERF, "a measurement: BEAGLE_E2E_PERF=1");
  test.setTimeout(300_000);
  await closeAllSessions();
  const context = await browser.newContext({ viewport: { width: 1600, height: 1000 } });
  const page = await context.newPage();
  await waitForSession(page, "/?auto-session");
  const cdp = await context.newCDPSession(page);
  await cdp.send("Performance.enable");
  // Past the animation budget of anything the start-up showed (a connecting pulse, a skeleton).
  await page.waitForTimeout(25_000);

  const rows: Row[] = [await quiet(page, cdp, 0, "idle")];
  for (let n = 1; n <= 3; n++) {
    if (n > 1) await addDesktop(page);
    await openClaude(page);
    if (n === 1 || n === 3) {
      rows.push(await quiet(page, cdp, n, "just after a streamed turn"));
      // Past the budget of anything a turn started (a cursor, a spinner, a ring): what an idle panel costs.
      await page.waitForTimeout(15_000);
      rows.push(await quiet(page, cdp, n, "idle"));
    }
  }

  // A turn still in flight but quiet (a long tool call, a background task): the panel says "working" for as long
  // as it lasts, which is where a spinner, a ring or a clock would keep the page drawing.
  const input = page.locator(`${active}.claude-layer .ai-chat .input-area textarea`);
  await input.fill("/hang");
  await input.press("Enter");
  await page.waitForTimeout(3_000);
  rows.push(await quiet(page, cdp, 3, "a turn in flight, quiet"));
  await page.waitForTimeout(15_000);
  rows.push(await quiet(page, cdp, 3, "same, 25 s on"));

  const lines = rows.map((r) =>
    `${r.panels} panel(s) ${r.phase.padEnd(26)} ` +
    Object.entries(r.perSecond).map(([k, v]) => `${k}/s ${v}`).join("  ") +
    (r.animations.length ? `  LOOPS: ${r.animations.join(", ")}` : "  no loops"));
  const report = ["Page work per second over 10 s of quiet (CDP Performance.getMetrics)", "", ...lines].join("\n");
  console.log(report);
  writeFileSync(resolve(__dirname, "..", "perf-idle-chats-report.txt"), report + "\n");
  writeFileSync(resolve(__dirname, "..", "perf-idle-chats-report.json"), JSON.stringify(rows, null, 2));

  // Only the idle rows: a turn still in flight is live work, and in the full motion tier its ring keeps turning for as
  // long as the turn is open (animation-budget.ts applies only where the tier is calm or static). Its cost is reported.
  for (const r of rows.filter((x) => x.phase === "idle")) {
    expect(r.animations, `${r.panels} idle panel(s): a CSS loop is still running`).toEqual([]);
  }
  await context.close();
});
