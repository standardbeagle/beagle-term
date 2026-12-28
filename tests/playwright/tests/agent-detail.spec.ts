// e2e: windows: local shell or ConPTY terminal
/**
 * The agent detail view: an agent's terminal fills what is left of its pane, under the notes its program pinned, one card at a
 * time. What it asks the user is in the window's one panel, and above the terminal is only a marker that opens it there.
 *
 * The agent is a fake: a real program named `claude` (claude.cmd on Windows, a shell script elsewhere), so the
 * daemon names it an agent from what it spawned (`process.activity {agent}`), exactly as for the real CLI. Started
 * at the shell's prompt with `/x`, it is an inline terminal in the PowerShell tab's transcript — the layout of the
 * user's screenshot. Before it waits, it posts four things with bctl under its own identity
 * (BEAGLE_PROCESS_TOKEN): two pinned notes, a panel, and a question.
 *
 *   1. The panel is a tab of the pane, in front, and no card (model pane-tabs). The carousel over it holds the
 *      two notes: "1 / 2"; next / prev move it. The question is on screen once: in the window's panel.
 *   2. The terminal reaches the bottom of its pane (no empty area under it), and gets more rows when the window grows.
 *   3. Answering the question in the panel takes the marker away; the notes stay.
 *   4. Collapsing leaves a strip; the collapse survives a reload (the desktop's daemon keeps it).
 *
 * Screenshots go to `test-results/agent-detail-shots/` at the repository root.
 */

import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, writeFileSync, chmodSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, textarea, runCommand, isWindows } from '../fixtures';
import { pickOption } from '../fixtures/questions';
import { e2eTmpdir } from '../fixtures/temp';

const active = '.desktop-content:not(.hidden)';
const cliDir = resolve(__dirname, '../../../tools/bctl');
const SHOTS = resolve(__dirname, '../../../test-results/agent-detail-shots');

const carousel = (page: Page) => page.locator(`${active} [data-testid="agent-carousel"]`);
const count = (page: Page) => carousel(page).getByTestId('agent-carousel-count');
const slide = (page: Page) => carousel(page).getByTestId('agent-carousel-slide');
const agentBlock = (page: Page) => page.locator(`${active} .exec-slot:not(.parked) .execution-block.stretched`);

/** The stretched terminal's xterm row count (xterm draws to a canvas; the app hangs the instance on its element). */
const xtermRows = (page: Page) => agentBlock(page).locator('.xterm').first().evaluate(
  (el) => (el as HTMLElement & { __beagleXterm?: { rows: number } }).__beagleXterm?.rows ?? 0);

/** Writes the fake agent and the bctl it posts with into `dir`; returns its path. */
function writeFakeAgent(dir: string, bc: string, token: string): string {
  const panel = join(dir, 'panel.json');
  writeFileSync(panel, JSON.stringify({ markdown: `| judge | score |\n|---|---|\n| astra | 8.81 |\n| glm | 8.90 |\n\nscore-${token}` }));
  const posts = [
    `surface pin "Pinned note ${token}" --id note-${token} --title "Note ${token}"`,
    `surface pin "Second note ${token}" --id note2-${token} --title "Second note ${token}"`,
    `surface post panel-${token} --kind markdown --title "Scorecard ${token}" --placement panel --data - < "${panel}"`,
    `notice post --kind action --title "Pick a database ${token}" --option pg=Postgres --option sq=SQLite --recommend pg`
  ];
  if (isWindows) {
    const f = join(dir, 'claude.cmd');
    writeFileSync(f, ['@echo off', 'title claude-task', ...posts.map((p) => `"${bc}" ${p}`),
      `echo claude-ready-${token}`, 'ping -n 900 127.0.0.1 >nul', ''].join('\r\n'));
    return f;
  }
  const f = join(dir, 'claude');
  writeFileSync(f, ['#!/bin/sh', "printf '\\033]0;claude-task\\007'", ...posts.map((p) => `'${bc}' ${p}`),
    `echo claude-ready-${token}`, 'while :; do sleep 60; done', ''].join('\n'));
  chmodSync(f, 0o755);
  return f;
}

test.describe('agent detail view', () => {
  test.setTimeout(300_000);

  test('the agent fills its pane under its pinned notes, its question is in the panel only, collapse kept across a reload',
    async ({ page }, testInfo) => {
      mkdirSync(SHOTS, { recursive: true });
      const token = randomUUID().slice(0, 8);
      const dir = mkdtempSync(join(e2eTmpdir(), `beagle-agent-detail-${token}-`));
      const bc = join(dir, isWindows ? 'bctl.exe' : 'bctl');
      execFileSync('go', ['build', '-o', bc, '.'], { cwd: cliDir, timeout: 180_000, stdio: 'pipe' });
      // A notice is filed under the project its poster's directory is in.
      execFileSync('git', ['init', '-q', dir], { stdio: 'pipe' });
      const agent = writeFakeAgent(dir, bc, token);
      const shoot = async (name: string) => {
        const path = join(SHOTS, `${name}.png`);
        await page.screenshot({ path }).catch(() => {});
        await testInfo.attach(name, { path, contentType: 'image/png' }).catch(() => {});
      };

      await closeAllSessions();
      await page.setViewportSize({ width: 1400, height: 820 });
      await page.goto('/?auto-session');
      await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

      const panel = page.getByTestId('notice-column');
      try {
        await runCommand(page, `Set-Location -LiteralPath '${dir.replace(/'/g, "''")}'`);
        // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
        await runCommand(page, `/x ${agent.replace(/\\/g, '/')}`);

        // ---- 1. the panel takes the pane; the carousel over it: the two notes, and the question once -----
        await expect(carousel(page), 'no carousel above the agent').toBeVisible({ timeout: 45_000 });
        await expect(count(page)).toHaveText('1 / 2', { timeout: 30_000 });
        await expect(carousel(page)).toHaveAttribute('aria-roledescription', 'carousel');
        await expect(slide(page)).toHaveAttribute('aria-label', new RegExp(`^1 of 2: Second note ${token}`));
        const marker = page.locator(`${active} [data-testid="post-marker"]:visible`);
        await expect(marker, 'not one button, in the title bar').toHaveAccessibleName(/^Asks you something: /, { timeout: 30_000 });
        await expect(carousel(page).getByTestId('post-marker')).toHaveCount(0);
        // The question is answerable in the panel: a notice's options, or — bctl asks a plain question through
        // the terminal's Program Question Protocol where the host has it — a round's.
        const question = page.locator('[data-testid="post-question"], [data-testid="post-round"]');
        await expect(panel.locator('[data-testid="post-question"], [data-testid="post-round"]')).toBeVisible({ timeout: 15_000 });
        await expect(question, 'the question is on screen twice').toHaveCount(1);
        const tab = (kind: 'cli' | 'surface') => page.locator(`${active} [data-testid="pane-tab"][data-tab-kind="${kind}"]`);
        await expect(tab('surface'), 'the panel is not a tab of the agent\'s pane').toHaveCount(1);
        await expect(tab('surface')).toContainText(`Scorecard ${token}`);
        await expect(tab('surface')).toHaveAttribute('aria-selected', 'true');
        await expect(page.locator(`${active} [data-testid="pane-panel-view"]`)).toContainText(`score-${token}`);
        await shoot('after-question-in-panel');

        await carousel(page).getByTestId('agent-carousel-next').click();
        await expect(count(page)).toHaveText('2 / 2');
        await expect(slide(page)).toContainText(`Note ${token}`);
        await shoot('after-carousel-note');
        await carousel(page).getByTestId('agent-carousel-prev').click();
        await expect(count(page)).toHaveText('1 / 2');

        // ---- 2. the terminal fills the rest of the pane, and grows with the window -------------------
        // Behind the panel until its tab is chosen; the reload below finds it still chosen.
        await tab('cli').locator('.glyph.own').click();
        await expect(tab('cli')).toHaveAttribute('aria-selected', 'true');
        await expect(agentBlock(page), 'the agent terminal is not stretched').toHaveCount(1, { timeout: 15_000 });
        const gap = async () => page.evaluate((sel) => {
          const block = document.querySelector(`${sel} .exec-slot:not(.parked) .execution-block.stretched`);
          const box = block?.closest('.output-container, .pane');
          if (!block || !box) return Number.NaN;
          return Math.abs(box.getBoundingClientRect().bottom - block.getBoundingClientRect().bottom);
        }, active);
        await expect.poll(gap, { timeout: 10_000, message: 'empty space under the agent terminal' }).toBeLessThanOrEqual(2);
        const carouselBottom = (await carousel(page).boundingBox())!.y + (await carousel(page).boundingBox())!.height;
        const blockTop = (await agentBlock(page).boundingBox())!.y;
        expect(blockTop, 'the terminal starts under the carousel').toBeGreaterThanOrEqual(carouselBottom - 1);

        await expect.poll(() => xtermRows(page), { timeout: 15_000 }).toBeGreaterThan(5);
        const rowsBefore = await xtermRows(page);
        // Moving between cards does not resize the terminal (a resize redraws the agent's whole screen): the
        // carousel keeps its tallest card's height.
        await carousel(page).getByTestId('agent-carousel-next').click();
        await page.waitForTimeout(800);
        expect(await xtermRows(page), 'switching cards resized the terminal').toBe(rowsBefore);
        await carousel(page).getByTestId('agent-carousel-next').click();
        await expect(count(page)).toHaveText('1 / 2');
        await page.setViewportSize({ width: 1400, height: 1020 });
        await expect.poll(() => xtermRows(page), { timeout: 15_000, message: 'the terminal did not refit to the taller window' })
          .toBeGreaterThan(rowsBefore + 3);
        await expect.poll(gap, { timeout: 10_000 }).toBeLessThanOrEqual(2);
        const rowsTall = await xtermRows(page);
        await shoot('after-stretched-tall');

        // ---- 3. answering the question takes the marker away -----------------------------------------
        // A notice starts from its recommendation (Postgres); a round is answered by choosing it.
        const roundOption = panel.locator('[data-testid="post-round-option"][data-option="pg"]');
        if (await roundOption.count()) await pickOption(roundOption);
        const send = panel.locator('[data-testid="post-round-send"], [data-testid="post-send"]');
        await expect(send).toBeEnabled({ timeout: 10_000 });
        await send.click();
        await expect(marker, 'the answered question still marks its terminal').toHaveCount(0, { timeout: 15_000 });
        await expect(count(page)).toHaveText('1 / 2');

        // ---- 4. collapse, kept across a reload -------------------------------------------------------
        await carousel(page).getByTestId('agent-carousel-collapse').click();
        await expect(carousel(page)).toHaveAttribute('data-collapsed', '');
        await expect(carousel(page).getByTestId('agent-carousel-strip-text')).toHaveText('2 pinned notes');
        await expect.poll(gap, { timeout: 10_000 }).toBeLessThanOrEqual(2);
        // The terminal takes the height the carousel gave back.
        await expect.poll(() => xtermRows(page), { timeout: 15_000, message: 'the terminal did not grow into the collapsed carousel' })
          .toBeGreaterThan(rowsTall);
        await shoot('after-collapsed');

        // Reload the page. Not `/?auto-session`, which opens one more shell and puts it in front: a plain load
        // restores the desktop as the daemon recorded it, the agent in front.
        await page.goto('/');
        const agentRow = page.locator('.children[data-active] [data-testid="process-row"]').filter({ hasText: 'claude-task' }).first();
        await expect(carousel(page).or(agentRow).first(), 'the agent was not restored after the reload').toBeVisible({ timeout: 60_000 });
        if (!(await carousel(page).isVisible())) await agentRow.click();
        await expect(carousel(page), 'the carousel did not come back after the reload').toBeVisible({ timeout: 60_000 });
        await expect(carousel(page)).toHaveAttribute('data-collapsed', '', { timeout: 15_000 });
        await expect(tab('cli'), 'the panel took the pane back on a reload').toHaveAttribute('aria-selected', 'true');
        await carousel(page).getByTestId('agent-carousel-expand').click();
        await expect(count(page)).toHaveText('1 / 2');
      } catch (error) {
        await shoot('failure');
        throw error;
      } finally {
        await closeAllSessions().catch(() => {});
      }
    });
});
