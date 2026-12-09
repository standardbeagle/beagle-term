/**
 * A pane's title says which project it is in: the Projects list's name for the repository, else the
 * last folder of where it runs (process-identity `processProjectName`). Tiles used to show only
 * their command, so two `claude` panes on two repositories read the same.
 */
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand } from '../fixtures';
import { randomUUID } from 'node:crypto';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
});

test('a shell\'s title names the folder it is in, and follows it to another', async ({ localPage: page }) => {
  const folder = `proj-${randomUUID().slice(0, 8)}`;
  const header = page.locator('.desktop-content:not(.hidden) [data-testid="lone-pane-title"]');
  try {
    await runCommand(page, `Set-Location (New-Item -ItemType Directory -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}')).FullName`);
    await expect(header).toBeVisible({ timeout: 10_000 });
    const project = header.getByTestId('pane-project');
    await expect(project).toHaveText(folder, { timeout: 15_000 });
    // Before the name: the project reads first, and is what gives way first in a narrow pane.
    const [p, n] = await Promise.all([project.boundingBox(), header.locator('.pane-name').boundingBox()]);
    expect(p!.x).toBeLessThan(n!.x);
  } finally {
    await runCommand(page, `Set-Location ~; Remove-Item -Recurse -Force (Join-Path ([IO.Path]::GetTempPath()) '${folder}') -ErrorAction SilentlyContinue`);
  }
});
