// e2e: windows: not yet tried on Linux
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
 * A MEASUREMENT, opt-in: BEAGLE_E2E_PERF=1. Writes perf-idle-chats-report.{txt,json} here. The assertions are the
 * ones that do not depend on the machine: an idle panel loops nothing; a live turn, past the animation budget, loops
 * only the working ring and orb (in the full motion tier they turn for as long as the turn is open, and every other
 * loop — a streaming cursor's blink — is still stopped at its budget); no requestAnimationFrame loop runs; and in the
 * calm and static tiers nothing loops at all. That is the guard against the old cost (an idle
 * WebView2 at ~85% of the app's CPU), with the ring's motion as the one thing allowed to move.
 */

const active = ".desktop-content:not(.hidden) ";
const QUIET_MS = 10_000;

type Metrics = Record<string, number>;
interface Row { panels: number; phase: string; perSecond: Metrics; animations: string[]; rafPerSecond: number }

/** The loops a live turn may run in the full tier: the working ring's light and the working orb's arc (Svelte scopes
 * the keyframes' names with a hash prefix, so the match is on the end of the name). */
const TURN_LOOPS = /(^|-)(ring-spin|orb-spin)$/;

/** A page-wide count of requestAnimationFrame calls: a loop asks for every frame, ~60 a second. */
const countRaf = () => {
  const w = window as unknown as { __rafCalls: number };
  const raf = window.requestAnimationFrame.bind(window);
  w.__rafCalls = 0;
  window.requestAnimationFrame = (cb: FrameRequestCallback) => { w.__rafCalls++; return raf(cb); };
};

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
  const rafCalls = () => page.evaluate(() => (window as unknown as { __rafCalls?: number }).__rafCalls ?? 0);
  const a = await metrics(cdp);
  const rafA = await rafCalls();
  await page.waitForTimeout(QUIET_MS);
  const b = await metrics(cdp);
  const rafB = await rafCalls();
  const per = (k: string, scale = 1) => Math.round(((b[k] - a[k]) * scale * 1000 * 1000) / QUIET_MS) / 1000;
  return {
    panels, phase,
    perSecond: {
      taskMs: per("TaskDuration", 1000), scriptMs: per("ScriptDuration", 1000), layoutMs: per("LayoutDuration", 1000),
      styleMs: per("RecalcStyleDuration", 1000), layouts: per("LayoutCount"), styles: per("RecalcStyleCount"),
    },
    animations: await runningLoops(page),
    rafPerSecond: Math.round(((rafB - rafA) * 1000 * 10) / QUIET_MS) / 10,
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
  await context.addInitScript(countRaf);
  const page = await context.newPage();
  await waitForSession(page, "/?auto-session");
  // The full tier, whatever the machine running the test says ("Always animate"): the tier in which the working ring
  // and orb are exempt from the animation budget (animation-budget.ts), so that exemption is what is under test.
  const setMotionPreference = (v: "auto" | "always") => page.evaluate(async (p) => {
    const mod = (await import("/src/lib/stores/settings.svelte.ts" as string)) as { settingsStore: { setMotionPreference(x: string): void } };
    mod.settingsStore.setMotionPreference(p);
  }, v);
  await setMotionPreference("always");
  await expect.poll(() => page.evaluate(() => document.documentElement.dataset.motion), { timeout: 10_000 }).toBe("full");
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
  // The same turn with the host's tier forced (as MotionMessageHandler's answer sets it): nothing may loop at all.
  for (const tier of ["calm", "static"] as const) {
    await page.evaluate((t) => { document.documentElement.dataset.motion = t; }, tier);
    rows.push(await quiet(page, cdp, 3, `same, tier ${tier}`));
  }
  await page.evaluate(() => { document.documentElement.dataset.motion = "full"; });

  const lines = rows.map((r) =>
    `${r.panels} panel(s) ${r.phase.padEnd(26)} ` +
    Object.entries(r.perSecond).map(([k, v]) => `${k}/s ${v}`).join("  ") +
    `  rAF/s ${r.rafPerSecond}` +
    (r.animations.length ? `  LOOPS: ${r.animations.join(", ")}` : "  no loops"));
  const report = ["Page work per second over 10 s of quiet (CDP Performance.getMetrics)", "", ...lines].join("\n");
  console.log(report);
  writeFileSync(resolve(__dirname, "..", "perf-idle-chats-report.txt"), report + "\n");
  writeFileSync(resolve(__dirname, "..", "perf-idle-chats-report.json"), JSON.stringify(rows, null, 2));

  for (const r of rows) {
    const where = `${r.panels} panel(s), ${r.phase}`;
    if (r.phase === "idle" || r.phase.includes("tier")) {
      // Idle, or a tier that says the machine cannot spare it: nothing loops.
      expect(r.animations, `${where}: a CSS loop is still running`).toEqual([]);
    } else if (r.phase === "same, 25 s on") {
      // A live turn in the full tier, past the budget: the working ring and orb turn for as long as it is open, and
      // nothing else loops (3 s in, a streaming cursor still blinks inside its budget; that row is judged on rAF only).
      const other = r.animations.filter((a) => !TURN_LOOPS.test(a.split(" on ")[0]));
      expect(other, `${where}: a loop other than the working ring and orb`).toEqual([]);
    } else if (!r.phase.startsWith("a turn in flight")) {
      continue; // just after a streamed turn: what settling costs is reported, not judged
    }
    // No requestAnimationFrame loop: one asks for every frame (~60/s); a stray frame or two is not a loop.
    expect(r.rafPerSecond, `${where}: a requestAnimationFrame loop`).toBeLessThan(2);
    // A turning ring or orb lays nothing out per frame. (An orb turned inside its svg cost ~30 layouts a second, one per
    // step of its steps(33) turn, for as long as it turned.) Style recalcs are not bounded: on the E2E box a turning
    // orb still costs one per step (~31 a second, ~3-6 ms of style a second for three panels), which this spec reports.
    expect(r.perSecond.layouts, `${where}: layouts every frame`).toBeLessThan(5);
  }
  await setMotionPreference("auto");
  await context.close();
});
