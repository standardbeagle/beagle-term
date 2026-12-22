// e2e: windows: not yet tried on Linux
import { test, expect } from '@playwright/test';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';

/**
 * A working mark turns only while its terminal's activity flows (ActivityFlow.cs, activity-flow.svelte.ts): while output
 * arrives, and until 4 s after the last of it; then it holds still and nothing on it animates. Nothing animates at all
 * while the window cannot be seen (minimized: the host's `window:state`, which WebView2 never reports to the page).
 *
 * The program is a fake that says it is working (OSC 7501 — the daemon's verdict, whatever its screen looks like),
 * prints a line every 300 ms for a few seconds, prints an end marker, and then sits silent, still "working".
 */
const isWindows = process.platform === 'win32';
const ACTIVE = '.desktop-content:not(.hidden)';
const TICKS = 20;

function posixFake(token: string): string {
  return [
    '#!/bin/sh',
    `printf '\\033]7501;state=working\\033\\\\'`,
    `i=0; while [ $i -lt ${TICKS} ]; do printf 'flow-${token} %s\\n' $i; i=$((i+1)); sleep 0.3; done`,
    `printf 'flow-end-${token}\\n'`,
    'sleep 600',
    ''
  ].join('\n');
}

function pwshFake(token: string): string {
  const script =
    '$e=[char]27; [Console]::Out.Write("$e]7501;state=working$e\\"); [Console]::Out.Flush();' +
    ` for ($i = 0; $i -lt ${TICKS}; $i++) { [Console]::Out.Write("flow-${token} $i\`r\`n"); [Console]::Out.Flush(); Start-Sleep -Milliseconds 300 };` +
    ` [Console]::Out.Write("flow-end-${token}\`r\`n"); [Console]::Out.Flush(); Start-Sleep 600`;
  return Buffer.from(script, 'utf16le').toString('base64');
}

async function writePosixFake(page: Page, token: string): Promise<string> {
  const b64 = Buffer.from(posixFake(token), 'utf8').toString('base64');
  const path = `/tmp/bt-ring-flow-${token}`;
  await runCommand(page, `[IO.File]::WriteAllBytes('${path}', [Convert]::FromBase64String('${b64}')); chmod +x ${path}`);
  return path;
}

async function blockText(page: Page, needle: string): Promise<string> {
  return page.evaluate((tok) => {
    const all = Array.from(document.querySelectorAll('.desktop-content:not(.hidden) .xterm')) as Array<
      HTMLElement & { __beagleXterm?: { buffer: { active: { length: number; getLine(i: number): { translateToString(t?: boolean): string } | undefined } } } }>;
    for (const el of all) {
      const buf = el.__beagleXterm?.buffer.active;
      if (!buf) continue;
      let text = '';
      for (let i = 0; i < buf.length; i++) text += (buf.getLine(i)?.translateToString(true) ?? '') + '\n';
      if (text.includes(tok)) return text;
    }
    return '';
  }, needle);
}

/** The play states of every animation on and under an element. */
function playStates(el: Locator): Promise<string[]> {
  return el.evaluate((node) => node.getAnimations({ subtree: true }).map((a) => a.playState));
}

/** Every infinite animation on the page that is running now. */
function runningLoops(page: Page): Promise<string[]> {
  return page.evaluate(() => document.getAnimations()
    .filter((a) => a.playState === 'running' && a.effect?.getTiming().iterations === Infinity)
    .map((a) => `${(a as CSSAnimation).animationName ?? 'animation'} on ${((a.effect as KeyframeEffect | null)?.target as Element | null)?.className ?? '?'}`));
}

async function setMinimized(page: Page, minimized: boolean): Promise<void> {
  await page.evaluate(async (m) => {
    const mod = (await import('/src/lib/stores/page-visibility.svelte.ts' as string)) as {
      pageVisibility: { setMinimized(v: boolean): void };
    };
    mod.pageVisibility.setMinimized(m);
  }, minimized);
}

test('a working mark turns while output flows, holds still 4 s after it stops, and nothing moves while minimized', async ({ browser }) => {
  test.setTimeout(180_000);
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');
    const token = randomUUID().slice(0, 8);
    const command = isWindows ? `pwsh -NoLogo -NoProfile -EncodedCommand ${pwshFake(token)}` : await writePosixFake(page, token);
    await runCommand(page, command);

    // The block's header orb: the daemon says it is working, and its output is flowing.
    const block = page.locator(`${ACTIVE} .execution-block`).last();
    const orb = block.locator('.orb[data-s="working"]').first();
    await expect.poll(() => blockText(page, `flow-${token} `), { timeout: 20_000 }).toContain(`flow-${token}`);
    await expect(block.locator('.orb.flow[data-s="working"]')).toHaveCount(1, { timeout: 10_000 });
    await expect.poll(() => playStates(orb)).toContain('running');

    // Minimized: nothing on the page animates (the host's window:state pauses everything).
    await setMinimized(page, true);
    try {
      await expect.poll(() => runningLoops(page), { timeout: 3_000 }).toEqual([]);
      expect(await page.evaluate(() => document.documentElement.hasAttribute('data-dormant'))).toBe(true);
    } finally {
      await setMinimized(page, false);
    }

    // The output ends: the orb keeps turning for the tail, then holds still — and is still "working".
    await expect.poll(() => blockText(page, `flow-end-${token}`), { timeout: 20_000 }).toContain(`flow-end-${token}`);
    const ended = Date.now();
    await expect(block.locator('.orb.flow')).toHaveCount(0, { timeout: 12_000 });
    const stoppedAfter = Date.now() - ended;
    // 4 s of tail, read on the daemon's 1 s tick: never at once, never long after.
    expect(stoppedAfter, `stopped ${stoppedAfter} ms after the last output`).toBeGreaterThanOrEqual(2_000);
    expect(stoppedAfter, `stopped ${stoppedAfter} ms after the last output`).toBeLessThanOrEqual(9_000);
    await expect(block.locator('.orb[data-s="working"]')).toHaveCount(1);

    // Idle: nothing in the block animates any more.
    await expect.poll(() => playStates(block).then((s) => s.filter((p) => p === 'running'))).toEqual([]);
  } finally {
    await ctx.close();
    // The fake sleeps for minutes and its desktop lives on the daemon: end it so the next page does not restore it.
    await closeAllSessions();
  }
});

/**
 * The static motion tier, through the host: "Never animate" is a fact the page passes (motion:input); the host's
 * MotionTierDecider answers static, the page writes `data-motion="static"`, and nothing on the page animates.
 */
test('Never animate: the host answers static, and nothing on the page animates', async ({ browser }) => {
  test.setTimeout(90_000);
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  const setPreference = (value: 'auto' | 'never') => page.evaluate(async (v) => {
    const mod = (await import('/src/lib/stores/settings.svelte.ts' as string)) as {
      settingsStore: { setMotionPreference(p: string): void };
    };
    mod.settingsStore.setMotionPreference(v);
  }, value);
  try {
    await waitForSession(page, '/?auto-session');
    // The host answers on start, whatever it decided.
    await expect.poll(() => page.evaluate(() => document.documentElement.dataset.motion ?? null), { timeout: 10_000 })
      .toMatch(/^(full|calm|static)$/);
    await setPreference('never');
    await expect.poll(() => page.evaluate(() => document.documentElement.dataset.motion), { timeout: 10_000 }).toBe('static');
    await expect.poll(() => runningLoops(page), { timeout: 5_000 }).toEqual([]);
  } finally {
    // A stored preference outlives the page: put it back for every spec after this one.
    await setPreference('auto').catch(() => {});
    await ctx.close();
  }
});
