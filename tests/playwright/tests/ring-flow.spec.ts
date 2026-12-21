import { test, expect } from '@playwright/test';
import type { Locator, Page } from '@playwright/test';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, runCommand, waitForSession } from '../fixtures';

/**
 * A working mark turns for as long as its terminal is working (processRingFlow): while output arrives AND while it is
 * silent — an agent thinking between outputs is working, and only silence past its threshold (`stalled`) changes the
 * look. It used to hold still 4 s after the last output (the daemon's flow), which made live work look dead on a
 * machine with power to spare. The window is held in the full motion tier ("Always animate") so the machine running the
 * test cannot decide for it. Nothing animates at all while the window cannot be seen (minimized: the host's
 * `window:state`, which WebView2 never reports to the page).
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

async function setMotionPreference(page: Page, value: 'auto' | 'always' | 'never'): Promise<void> {
  await page.evaluate(async (v) => {
    const mod = (await import('/src/lib/stores/settings.svelte.ts' as string)) as {
      settingsStore: { setMotionPreference(p: string): void };
    };
    mod.settingsStore.setMotionPreference(v);
  }, value);
}

async function setMinimized(page: Page, minimized: boolean): Promise<void> {
  await page.evaluate(async (m) => {
    const mod = (await import('/src/lib/stores/page-visibility.svelte.ts' as string)) as {
      pageVisibility: { setMinimized(v: boolean): void };
    };
    mod.pageVisibility.setMinimized(m);
  }, minimized);
}

test('a working mark turns while output flows and keeps turning while it is silent, and nothing moves while minimized', async ({ browser }) => {
  test.setTimeout(180_000);
  await closeAllSessions();
  const ctx = await browser.newContext();
  const page = await ctx.newPage();
  try {
    await waitForSession(page, '/?auto-session');
    await setMotionPreference(page, 'always');
    await expect.poll(() => page.evaluate(() => document.documentElement.dataset.motion), { timeout: 10_000 }).toBe('full');
    const token = randomUUID().slice(0, 8);
    const command = isWindows ? `pwsh -NoLogo -NoProfile -EncodedCommand ${pwshFake(token)}` : await writePosixFake(page, token);
    await runCommand(page, command);

    // The block's header orb: the daemon says it is working, and its output is flowing.
    const block = page.locator(`${ACTIVE} .execution-block`).last();
    const orb = block.locator('.orb[data-s="working"]').first();
    // The box around the svg is what turns (Chromium composites no animation of an SVG element).
    const turning = orb.locator('xpath=..');
    await expect.poll(() => blockText(page, `flow-${token} `), { timeout: 20_000 }).toContain(`flow-${token}`);
    await expect(block.locator('.orb.flow[data-s="working"]')).toHaveCount(1, { timeout: 10_000 });
    await expect.poll(() => playStates(turning)).toContain('running');

    // Minimized: nothing on the page animates (the host's window:state pauses everything).
    await setMinimized(page, true);
    try {
      await expect.poll(() => runningLoops(page), { timeout: 3_000 }).toEqual([]);
      expect(await page.evaluate(() => document.documentElement.hasAttribute('data-dormant'))).toBe(true);
    } finally {
      await setMinimized(page, false);
    }

    // The output ends and it is still working: the orb keeps turning well past the old 4 s tail (the daemon's flow is
    // off by then), and no animation budget cuts it off in the full tier.
    await expect.poll(() => blockText(page, `flow-end-${token}`), { timeout: 20_000 }).toContain(`flow-end-${token}`);
    await page.waitForTimeout(9_000);
    await expect(block.locator('.orb.flow[data-s="working"]')).toHaveCount(1);
    expect(await playStates(turning)).toContain('running');
  } finally {
    await setMotionPreference(page, 'auto').catch(() => {});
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
