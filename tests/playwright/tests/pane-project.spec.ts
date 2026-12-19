/**
 * A pane's header says where it is: its directory, with the end kept (formatPlacePath), and the project with its
 * branch when the directory alone does not name it (tile-header `headerProject`).
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';
import { randomUUID } from 'node:crypto';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a shell\'s header names the folder it is in, and follows it to another', async ({ localPage: page }) => {
  const folder = `proj-${randomUUID().slice(0, 8)}`;
  const header = page.locator('.desktop-content:not(.hidden) [data-testid="lone-pane-title"]');
  try {
    await runCommand(page, `Set-Location (New-Item -ItemType Directory -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}')).FullName`);
    await expect(header).toBeVisible({ timeout: 10_000 });
    // One header row (core-state UI, Decision 2): the shell's name on the left, its place on the right — the
    // directory, whose last folder says the project, so no separate project label repeats it.
    const cwd = header.getByTestId('pane-cwd');
    await expect(cwd).toHaveAttribute('data-path', new RegExp(`${folder}$`), { timeout: 15_000 });
    await expect(cwd).toContainText(folder);
    const [c, n] = await Promise.all([cwd.boundingBox(), header.getByTestId('pane-name').boundingBox()]);
    expect(c!.x).toBeGreaterThan(n!.x);
  } finally {
    await runCommand(page, `Set-Location ~; Remove-Item -Recurse -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}') -ErrorAction SilentlyContinue`);
  }
});
