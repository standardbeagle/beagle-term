import type { Page } from '@playwright/test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, textarea, fileEditor, cmEditor, cmContent, editorCloseBtn } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * Checks (docs/features/checks.md): the daemon recognises a build typed in a terminal, keeps its outcome,
 * and the window shows it — a chip on the block, a Checks panel with the diagnostic, file:line opening the
 * editor at the line, and Rerun running the recorded command again in the same terminal and directory.
 *
 * A real `dotnet build` of a two-file project in a temp directory: the SDK is on every machine that runs
 * this suite (it builds the app), and a project with no packages restores offline.
 */

const active = '.desktop-content:not(.hidden) .exec-slot:not(.parked) ';
const BUILD_BUDGET = 240_000;

let root: string;

const PROJECT = `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>
</Project>
`;
const BROKEN = 'class P\n{\n    static void Main() { int brokenLine = 1 }\n}\n';
const FIXED = 'class P\n{\n    static void Main() { int brokenLine = 1; System.Console.WriteLine(brokenLine); }\n}\n';

test.beforeAll(() => {
  root = mkdtempSync(join(e2eTmpdir(), 'beagle-checks-e2e-'));
  writeFileSync(join(root, 'checks-e2e.csproj'), PROJECT);
  writeFileSync(join(root, 'Program.cs'), BROKEN);
});

test.afterAll(async ({ localPage }) => {
  // The shell outlives this file: move it out before its folder goes, or the next file's programs start nowhere.
  try {
    await runCommand(localPage, 'Set-Location -LiteralPath ([IO.Path]::GetTempPath())');
  } finally {
    rmSync(root, { recursive: true, force: true });
  }
});

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

const chip = (page: Page) => page.locator(`${active}[data-testid="execution-checks-chip"]`).last();
const widget = (page: Page) => page.locator('[data-testid="checks-widget"]').last();
const buildRow = (page: Page) => widget(page).locator('[data-testid="check-row"][data-kind="build"]');

test('a failing build is recognised, opened at its line, fixed and rerun to a pass', async ({ localPage: page }) => {
  test.setTimeout(BUILD_BUDGET * 2 + 60_000);

  await runCommand(page, `Set-Location '${root.replace(/'/g, "''")}'`);
  await textarea(page).fill('dotnet build');
  await textarea(page).press('Enter');

  // The daemon recognised the build and, when it ended, recorded it failed: the block's chip says so.
  await expect(chip(page)).toBeVisible({ timeout: BUILD_BUDGET });
  await expect(chip(page)).toHaveAttribute('data-state', 'failed', { timeout: BUILD_BUDGET });

  // The chip opens the Checks panel for the repository, with the compiler's diagnostic in it.
  await chip(page).click();
  await expect(widget(page)).toBeVisible({ timeout: 10_000 });
  await expect(buildRow(page)).toHaveAttribute('data-state', 'failed');
  // A failed build is a verdict the run delivered, so the ring asks for nothing (checkActivityState).
  await expect(buildRow(page).locator('.state-ring')).toHaveAttribute('data-state', 'ready');
  const location = buildRow(page).locator('[data-testid="check-diagnostic-location"]').first();
  await expect(location).toContainText('Program.cs:3');

  // file:line opens the editor on that file, at that line.
  await location.click();
  await expect(fileEditor(page)).toBeVisible({ timeout: 15_000 });
  await expect(cmEditor(page)).toBeVisible({ timeout: 10_000 });
  await expect(cmContent(page)).toContainText('brokenLine', { timeout: 10_000 });
  await expect(page.locator('.desktop-content:not(.hidden) .file-editor .cm-activeLine').first()).toContainText('brokenLine', { timeout: 10_000 });
  // The editor covers the panel; closing it brings the panel back.
  await editorCloseBtn(page).click();
  await expect(fileEditor(page)).toBeHidden({ timeout: 10_000 });
  await expect(widget(page)).toBeVisible({ timeout: 10_000 });

  // Fix it on disk and press Rerun: the recorded command runs again in its terminal and directory.
  writeFileSync(join(root, 'Program.cs'), FIXED);
  await expect(buildRow(page).locator('[data-testid="check-rerun"]')).toBeEnabled({ timeout: 10_000 });
  await buildRow(page).locator('[data-testid="check-rerun"]').click();
  await expect(buildRow(page)).toHaveAttribute('data-state', 'passed', { timeout: BUILD_BUDGET });
  await expect(buildRow(page).locator('.state-ring')).toHaveAttribute('data-state', 'ready');
  await expect(buildRow(page).locator('[data-testid="check-diagnostic-location"]')).toHaveCount(0);
});
