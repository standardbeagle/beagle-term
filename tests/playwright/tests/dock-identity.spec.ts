// e2e: windows: branches on win32
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, closeDockedProcesses } from '../fixtures/index';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * Two agents in the dock must be told apart at a glance, and hovering one must say what it is.
 *
 * The fakes are real programs named like agents — a batch file claude.cmd / codex.cmd on Windows, a
 * shell script claude / codex elsewhere, each setting its title and then waiting — each started in
 * its own git repository on its own branch. So the whole chain runs: the daemon names the agent from what it spawned
 * (`process.activity {agent}`), the spawn reply carries the repository it read in that directory,
 * and the card leads with that project, marks the agent, and the hover card lists the details.
 *
 * Screenshots of the dock go to `test-results/dock-identity-shots/` at the repository root (beside
 * the runner's journal, which a later playwright process does not empty), named `before-*` when the
 * card has no identity mark (the build under test predates it) and `after-*` when it has.
 */
test.describe.configure({ mode: 'serial' });

const isWindows = process.platform === 'win32';
const SHOTS = resolve(__dirname, '../../../test-results/dock-identity-shots');
const ACTIVE = '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test.afterEach(async ({ localPage }) => {
  await closeDockedProcesses(localPage);
});

/** Runs a PowerShell script in the session's runspace, encoded so the command line stays one word. */
async function runScript(page: Page, script: string): Promise<void> {
  const b64 = Buffer.from(script, 'utf8').toString('base64');
  await runCommand(page, `& ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('${b64}'))))`);
}

/** Makes the two repositories and the two fake agents under `base`. */
function setupScript(base: string): string {
  const lit = (s: string) => `'${s.replace(/'/g, "''")}'`;
  return [
    `$b = ${lit(base)}`,
    'New-Item -ItemType Directory -Force $b | Out-Null',
    "foreach ($r in @(@('alpha-proj','feat/alpha'), @('beta-proj','fix/beta'))) {",
    '  $d = Join-Path $b $r[0]',
    '  git init -q -b $r[1] $d',
    '  git -C $d -c user.email=e2e@example.invalid -c user.name=e2e commit -q --allow-empty -m init',
    '}',
    'if ($IsWindows) {',
    "  foreach ($n in 'claude','codex') { [IO.File]::WriteAllText((Join-Path $b \"$n.cmd\"), \"@echo off`r`ntitle $n-task`r`necho $n-ready`r`nping -n 600 127.0.0.1 >nul`r`n\") }",
    '} else {',
    "  foreach ($n in 'claude','codex') {",
    '    $f = Join-Path $b $n',
    "    [IO.File]::WriteAllText($f, \"#!/bin/sh`nprintf '\\033]0;$n-task\\007'`necho $n-ready`nwhile :; do sleep 60; done`n\")",
    '    chmod +x $f',
    '  }',
    '}'
  ].join('\n');
}

/** Starts the fake `agent` in `repoDir` and docks its block. */
async function startAndDock(page: Page, base: string, agent: 'claude' | 'codex', repoDir: string): Promise<void> {
  await runCommand(page, `Set-Location -LiteralPath '${repoDir.replace(/'/g, "''")}'`);
  // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
  const exe = (isWindows ? join(base, `${agent}.cmd`) : join(base, agent)).replace(/\\/g, '/');
  await runCommand(page, `/x ${exe}`);
  // The header leads with the daemon's name for it (its title, `<agent>-task`); the `/x` command line is its tooltip.
  const block = page.locator(ACTIVE).filter({ hasText: `${agent}` }).filter({ has: page.locator('[data-testid="pane-dock"]') }).last();
  await expect(block.locator('[data-testid="pane-dock"]')).toBeVisible({ timeout: 30_000 });
  await block.locator('[data-testid="pane-dock"]').click();
}

test('two agents on different projects read differently in the dock, and hovering one shows its details', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  mkdirSync(SHOTS, { recursive: true });

  const base = join(e2eTmpdir(), `bt-dock-${randomUUID().slice(0, 8)}`);
  await runScript(page, setupScript(base));
  await startAndDock(page, base, 'claude', join(base, 'alpha-proj'));
  await startAndDock(page, base, 'codex', join(base, 'beta-proj'));

  const rail = page.locator('aside.dock-sidebar');
  const cards = rail.locator('.dock-card');
  await expect(cards).toHaveCount(2, { timeout: 15_000 });

  // Give the daemon's 1s activity tick a moment so the screenshot shows what a user would see.
  const hasIdentity = (await page.locator('[data-testid="dock-mark"]').count()) > 0;
  const label = hasIdentity ? 'after' : 'before';
  if (hasIdentity) {
    await expect(rail.locator('.dock-card[data-agent="claude"]')).toHaveCount(1, { timeout: 20_000 });
    await expect(rail.locator('.dock-card[data-agent="codex"]')).toHaveCount(1, { timeout: 20_000 });
  } else {
    await page.waitForTimeout(3_000);
  }
  await rail.screenshot({ path: join(SHOTS, `${label}-dock.png`) });
  await page.screenshot({ path: join(SHOTS, `${label}-window.png`) });

  // The old card had no identity: hover its native tooltip for the record, then stop — the rest is
  // the new card's contract.
  if (!hasIdentity) {
    await cards.first().hover();
    await page.waitForTimeout(1_500);
    await page.screenshot({ path: join(SHOTS, 'before-hover.png') });
    expect(hasIdentity, 'this build predates the dock identity (screenshots taken)').toBe(true);
    return;
  }

  const claude = rail.locator('.dock-card[data-agent="claude"]');
  const codex = rail.locator('.dock-card[data-agent="codex"]');

  // Different agents: different marks and colours.
  await expect(claude.locator('[data-testid="dock-mark"]')).toHaveAttribute('data-mark', 'Cl');
  await expect(codex.locator('[data-testid="dock-mark"]')).toHaveAttribute('data-mark', 'Cx');
  const stripe = (card: typeof claude) => card.evaluate((el) => getComputedStyle(el).getPropertyValue('--agent-color').trim());
  expect(await stripe(claude)).not.toBe(await stripe(codex));

  // Different projects lead each card, with the branch beneath.
  await expect(claude.locator('[data-testid="dock-lead"]')).toHaveText('alpha-proj', { timeout: 15_000 });
  await expect(codex.locator('[data-testid="dock-lead"]')).toHaveText('beta-proj', { timeout: 15_000 });
  await expect(claude.locator('[data-testid="dock-branch"]')).toHaveText('feat/alpha');
  await expect(codex.locator('[data-testid="dock-branch"]')).toHaveText('fix/beta');
  // The title each fake set is its task, beside the branch.
  await expect(claude.locator('[data-testid="dock-sub"]')).toContainText('claude-task', { timeout: 15_000 });
  await expect(codex.locator('[data-testid="dock-sub"]')).toContainText('codex-task', { timeout: 15_000 });
  await expect(claude).toHaveAttribute('aria-label', /^Claude Code: alpha-proj, feat\/alpha — /);

  // A pass-over shows nothing.
  await claude.hover();
  await page.mouse.move(5, 5);
  await page.waitForTimeout(700);
  await expect(page.locator('[data-testid="dock-hover"]')).toHaveCount(0);

  // A rest shows the details beside the card.
  await claude.hover();
  const tip = page.locator('[data-testid="dock-hover"]');
  await expect(tip).toBeVisible({ timeout: 3_000 });
  await expect(tip).toHaveAttribute('role', 'tooltip');
  await expect(tip.locator('[data-testid="dock-hover-lead"]')).toHaveText('alpha-proj');
  await expect(tip.locator('[data-row="agent"] .value')).toHaveText(/^Claude Code/);
  await expect(tip.locator('[data-row="project"] .value')).toHaveText('alpha-proj · feat/alpha');
  await expect(tip.locator('[data-row="cwd"] .value')).toContainText('alpha-proj');
  // This computer by its own name, as the backend reported it (ComputerName), never "local".
  const thisPc = await page.evaluate(async () => {
    const m = (await import('/src/lib/utils/host-name.ts' as string)) as { hostLabelOf(k: string): string };
    return m.hostLabelOf('local');
  });
  expect(thisPc).not.toBe('local');
  await expect(tip.locator('[data-row="host"] .value')).toHaveText(thisPc);
  await expect(tip.locator('[data-row="state"] .value')).not.toBeEmpty();
  await expect(tip.locator('[data-row="desktop"] .value')).not.toBeEmpty();
  // The card is described by its details AND by the dock's keyboard help (dock-keys-<desktop>):
  // aria-describedby is a list of ids, and the details must be one of them.
  const describedBy = async (el: typeof claude) => ((await el.getAttribute('aria-describedby')) ?? '').split(/\s+/);
  expect(await describedBy(claude)).toContain(await tip.getAttribute('id'));
  // The card keeps focus where it was: opening details moves nothing.
  expect(await page.evaluate(() => document.activeElement?.closest('[data-testid="dock-hover"]') ?? null)).toBeNull();
  await page.screenshot({ path: join(SHOTS, 'after-hover.png') });
  await tip.screenshot({ path: join(SHOTS, 'after-hover-card.png') });

  // The pointer may travel onto the details without losing them.
  await tip.hover();
  await page.waitForTimeout(500);
  await expect(tip).toBeVisible();

  // And leaving both closes them.
  await page.mouse.move(5, 5);
  await expect(tip).toHaveCount(0, { timeout: 2_000 });

  // ── The Sessions rail: the same two processes, the same identity (process-identity.ts) ──────
  // `rail-before-*` when the rows predate it (the build under test has no rail mark), else `rail-after-*`.
  const sidebar = page.locator('nav.sidebar');
  const rows = sidebar.locator('.children[data-active] [data-testid="process-row"]');
  const railHasIdentity = (await sidebar.locator('[data-testid="rail-mark"]').count()) > 0;
  if (!railHasIdentity) {
    await page.waitForTimeout(1_000);
    await sidebar.screenshot({ path: join(SHOTS, 'rail-before-sidebar.png') });
    await rows.filter({ hasText: 'claude' }).first().hover();
    await page.waitForTimeout(1_500);
    await page.screenshot({ path: join(SHOTS, 'rail-before-hover.png') });
    expect(railHasIdentity, 'this build predates the rail identity (screenshots taken)').toBe(true);
    return;
  }
  const claudeRow = rows.and(sidebar.locator('[data-agent="claude"]'));
  const codexRow = rows.and(sidebar.locator('[data-agent="codex"]'));
  await expect(claudeRow).toHaveCount(1, { timeout: 15_000 });
  await expect(codexRow).toHaveCount(1, { timeout: 15_000 });
  await expect(claudeRow.locator('[data-testid="rail-mark"]')).toHaveAttribute('data-mark', 'Cl');
  await expect(codexRow.locator('[data-testid="rail-mark"]')).toHaveAttribute('data-mark', 'Cx');
  // The row leads with the terminal's one name (docs/design/terminal-names.md: here the title each fake set), the
  // project and branch under it.
  await expect(claudeRow.locator('[data-testid="rail-lead"]')).toHaveText('claude-task', { timeout: 15_000 });
  await expect(codexRow.locator('[data-testid="rail-lead"]')).toHaveText('codex-task', { timeout: 15_000 });
  await expect(claudeRow).toContainText('alpha-proj · feat/alpha');
  await expect(codexRow).toContainText('beta-proj · fix/beta');
  // The raw path the row used to lead with is gone from it (kept only as the tooltip).
  await expect(claudeRow.locator('[data-testid="rail-lead"]')).not.toContainText('/');
  expect(await stripe(claudeRow)).not.toBe(await stripe(codexRow));
  await sidebar.screenshot({ path: join(SHOTS, 'rail-after-sidebar.png') });

  // Hovering a row shows the dock's details card for it.
  await claudeRow.hover();
  const rowTip = page.locator('[data-testid="dock-hover"]');
  await expect(rowTip).toBeVisible({ timeout: 3_000 });
  await expect(rowTip.locator('[data-testid="dock-hover-lead"]')).toHaveText('alpha-proj');
  await expect(rowTip.locator('[data-row="project"] .value')).toHaveText('alpha-proj · feat/alpha');
  expect(await describedBy(claudeRow)).toContain(await rowTip.getAttribute('id'));
  await page.screenshot({ path: join(SHOTS, 'rail-after-hover.png') });
  await page.mouse.move(5, 5);
  await expect(rowTip).toHaveCount(0, { timeout: 2_000 });
});
