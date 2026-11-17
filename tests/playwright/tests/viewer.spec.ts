import { test, expect, type Page } from '@playwright/test';
import { gotoApp, textarea, tabs, newTabButton, clickNewDesktop, runCommand } from '../fixtures';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';

/**
 * E2E coverage for the `/view` file viewer — the `view:open` / `view:readFile` chain.
 *
 * Per `.claude/rules/e2e-test-requirements.md` this rides the session bridge, so unit tests alone
 * do not satisfy acceptance. The full chain is:
 *
 *   /view <path> → view:open → ViewMessageHandler → ISessionContext.ProbeFileAsync
 *                → bridge file.stat → view:info → ViewerOverlay
 *   TreeViewer   → view:readFile → ReadFileContentAsync → bridge file.read(maxBytes)
 *                → view:fileContent → parsed tree
 *
 * The regression this exists to catch: the probe used to infer existence from `file.read`, which
 * answers a missing file with empty content and `isNew = true` rather than an error. The `isNew`
 * flag was discarded, so every nonexistent path reported `exists: true, size: 0` and the viewer
 * opened an empty pane instead of saying "File not found". Nothing below the GUI failed, so no
 * handler unit test saw it — only the rendered overlay does.
 *
 * Fixture files are written with `node:fs` rather than through session commands. These tests drive
 * a LOCAL session, whose host is the machine running Playwright, so the direct write is equivalent
 * and removes two sources of flake: PowerShell quoting, and scraping a resolved path back out of
 * the execution block's DOM. A remote-session variant would have to create files in-session.
 *
 * Selectors come from the real components:
 *   OverlayStack.svelte   → .overlay-layer.viewer-layer
 *   ViewerOverlay.svelte  → .loading-state, .error-state .error-message
 *   TreeViewer.svelte     → .tree-viewer, .tree-container
 *   TreeNode.svelte       → .tree-node
 *   MarkdownViewer.svelte → .markdown-viewer, .markdown-body, .markdown-raw
 */

const active = '.desktop-content:not(.hidden) ';

const viewerLayer = (page: Page) => page.locator(`${active}.overlay-layer.viewer-layer`);
const viewerError = (page: Page) => viewerLayer(page).locator('.error-state .error-message');
const treeViewer = (page: Page) => viewerLayer(page).locator('.tree-viewer');
const treeContainer = (page: Page) => viewerLayer(page).locator('.tree-container');
const treeNodes = (page: Page) => treeContainer(page).locator('.tree-node');

let fixtureDir: string;

test.beforeAll(() => {
  fixtureDir = mkdtempSync(join(tmpdir(), 'beagle-e2e-view-'));
});

test.afterAll(() => {
  rmSync(fixtureDir, { recursive: true, force: true });
});

/** Absolute path inside the per-run fixture directory. Not created. */
function fixturePath(name: string): string {
  return join(fixtureDir, name);
}

/** Write a UTF-8 fixture file (no BOM — a BOM would break the viewer's JSON parse). */
function writeFixture(name: string, content: string): string {
  const path = fixturePath(name);
  writeFileSync(path, content, { encoding: 'utf8' });
  return path;
}

/** Open the viewer via the /view slash command and wait past the loading state. */
async function openViewer(page: Page, path: string): Promise<void> {
  const ta = textarea(page);
  await ta.fill(`/view ${path}`);
  await ta.press('Enter');
  await expect(viewerLayer(page)).toBeVisible({ timeout: 10_000 });
  await expect(viewerLayer(page).locator('.loading-state')).toHaveCount(0, { timeout: 20_000 });
}

/**
 * Expand the tree's root node. TreeViewer renders the root collapsed — it shows only the file path
 * and a `{n keys}` summary — so leaf values are not in the DOM until the toggle is clicked.
 */
async function expandRoot(page: Page): Promise<void> {
  const toggle = treeContainer(page).locator('.tree-node .node-row .toggle').first();
  await expect(toggle).toBeVisible({ timeout: 10_000 });
  await toggle.click();
}

/** Close the viewer overlay so the terminal input is reachable again. */
async function closeViewer(page: Page): Promise<void> {
  await page.keyboard.press('Escape');
  await expect(viewerLayer(page)).toHaveCount(0, { timeout: 10_000 });
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 15_000 });
}

test.beforeEach(async ({ page }) => {
  await gotoApp(page);
});

test('a missing file reports not-found instead of opening an empty viewer', async ({ page }) => {
  await openViewer(page, fixturePath('never-created.json'));

  // The regression rendered a viewer pane here (exists: true, size: 0) with no error at all.
  await expect(viewerError(page)).toBeVisible({ timeout: 10_000 });
  await expect(viewerError(page)).toHaveText(/not found/i);
  await expect(treeViewer(page)).toHaveCount(0);
});

test('an existing JSON file renders in the tree viewer', async ({ page }) => {
  const path = writeFixture('basic.json', '{"alpha":1,"beta":"e2e-viewer-marker"}');

  await openViewer(page, path);

  await expect(treeViewer(page)).toBeVisible({ timeout: 15_000 });
  await expect(viewerError(page)).toHaveCount(0);
  await expect(treeNodes(page).first()).toBeVisible({ timeout: 10_000 });

  // The collapsed root already proves the content parsed; expanding proves the values arrived.
  await expect(treeContainer(page)).toContainText('{2 keys}');
  await expandRoot(page);
  await expect(treeContainer(page)).toContainText('e2e-viewer-marker');
});

test('multi-byte content survives the bounded host-side read', async ({ page }) => {
  // file.read now decodes a byte-bounded buffer rather than calling ReadAllTextAsync, and the
  // probe reports byte length where it used to report UTF-16 character count. A file whose byte
  // and character counts differ is the case that would expose a mis-sized read as mojibake or a
  // truncated tail.
  const path = writeFixture('utf8.json', '{"greeting":"héllo → 世界","tail":"e2e-tail-marker"}');

  await openViewer(page, path);

  await expect(treeViewer(page)).toBeVisible({ timeout: 15_000 });
  await expandRoot(page);

  await expect(treeContainer(page)).toContainText('héllo → 世界');
  // The last value proves nothing was lost off the end of the buffer.
  await expect(treeContainer(page)).toContainText('e2e-tail-marker');
});

test('the viewer is scoped to its own desktop', async ({ page }) => {
  // Overlays live in per-desktop state (DesktopOverlayState). A viewer opened on one desktop must
  // not follow the user to another — the same isolation every session feature owes.
  const path = writeFixture('isolation.json', '{"desktop":"one","marker":"e2e-desktop-one-marker"}');

  await openViewer(page, path);
  await expect(treeViewer(page)).toBeVisible({ timeout: 15_000 });
  await expandRoot(page);
  await expect(treeContainer(page)).toContainText('e2e-desktop-one-marker', { timeout: 15_000 });

  // Second local desktop.
  const tabsBefore = await tabs(page).count();
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(tabsBefore + 1, { timeout: 10_000 });
  await tabs(page).nth(tabsBefore).click();

  const picker = page.locator('.autocomplete-input');
  if (await picker.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await picker.fill('local');
    await picker.press('Enter');
  }
  await expect(textarea(page)).toHaveAttribute('placeholder', /Enter command/, { timeout: 30_000 });

  // The new desktop has no viewer, and none of the first desktop's content.
  await expect(viewerLayer(page)).toHaveCount(0);
  await expect(page.locator(active.trim())).not.toContainText('e2e-desktop-one-marker');

  // Switching back restores it.
  await tabs(page).nth(tabsBefore - 1).click();
  await expect(viewerLayer(page)).toBeVisible({ timeout: 10_000 });
  await expect(treeContainer(page)).toContainText('e2e-desktop-one-marker', { timeout: 15_000 });

  await closeViewer(page);
});

// --- Relative paths, Markdown, and text encoding ------------------------------------------------
//
// The report this covers: on a session whose cwd was a docs directory, `/view README.md` said
// "File not found" (the host resolved the name against $HOME, not the session's cwd), and the same
// file opened from a listing showed `ðŸš€` / `â”œâ”€â”€` (served as text/plain with no charset, so
// the page decoded UTF-8 as Latin-1). Markdown now renders, KaTeX included, with a raw toggle.

const markdownViewer = (page: Page) => viewerLayer(page).locator('.markdown-viewer');
const markdownBody = (page: Page) => viewerLayer(page).locator('.markdown-body');

/** A 1x1 PNG, so a document-relative image can be proven to load (naturalWidth > 0). */
const ONE_PIXEL_PNG = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
  'base64'
);

const README = [
  '# Bifrost 🚀',
  '',
  'Energy: $E=mc^2$ and box drawing below.',
  '',
  '$$\\int_0^1 x\\,dx$$',
  '',
  '```',
  '├── src',
  '└── docs',
  '```',
  '',
  '<script>window.__e2eMdPwned = true</script>',
  '',
  '<img src="nope" onerror="window.__e2eMdPwned = true">',
  '',
  '![pixel](img/pixel.png) ![tracker](https://tracker.invalid/pixel.gif)',
  '',
  '[next doc](guide/other.md) · [outside](https://example.invalid/page)',
  '',
  'e2e-markdown-tail-marker',
].join('\n');

test.describe('relative paths, Markdown and text encoding', () => {
  let docsDir: string;

  test.beforeAll(() => {
    docsDir = join(fixtureDir, 'docs');
    mkdirSync(join(docsDir, 'img'), { recursive: true });
    mkdirSync(join(docsDir, 'guide'), { recursive: true });
    writeFileSync(join(docsDir, 'README.md'), README, { encoding: 'utf8' });
    writeFileSync(join(docsDir, 'img', 'pixel.png'), ONE_PIXEL_PNG);
    writeFileSync(join(docsDir, 'guide', 'other.md'), '# Other doc\n\ne2e-other-doc-marker\n', { encoding: 'utf8' });
    writeFileSync(join(docsDir, 'notes.txt'), 'héllo → 世界 🚀\n├── src\n└── e2e-text-tail-marker\n', { encoding: 'utf8' });
  });

  /** Move the session into the docs directory, so the paths below are relative to it. */
  async function cdIntoDocs(page: Page): Promise<void> {
    await runCommand(page, `Set-Location -LiteralPath '${docsDir.replace(/'/g, "''")}'`);
  }

  test('/view of a relative Markdown path renders it from the session cwd', async ({ page }) => {
    const dialogs: string[] = [];
    page.on('dialog', (d) => { dialogs.push(d.message()); void d.dismiss(); });
    await cdIntoDocs(page);

    await openViewer(page, 'README.md');

    await expect(viewerError(page)).toHaveCount(0);
    await expect(markdownBody(page)).toBeVisible({ timeout: 15_000 });
    // The viewer is pinned to the file the host opened, not to the name as typed.
    await expect(markdownViewer(page).locator('.file-name')).toHaveAttribute('title', join(docsDir, 'README.md'));

    await expect(markdownBody(page).locator('h1')).toHaveText('Bifrost 🚀');
    await expect(markdownBody(page).locator('.katex').first()).toBeVisible();
    expect(await markdownBody(page).locator('.katex').count()).toBeGreaterThanOrEqual(2);
    await expect(markdownBody(page).locator('.math-display .katex')).toHaveCount(1);
    await expect(markdownBody(page)).toContainText('├── src');
    await expect(markdownBody(page)).toContainText('e2e-markdown-tail-marker');
    await expect(markdownBody(page)).not.toContainText('ðŸ');
    await expect(markdownBody(page)).not.toContainText('â”');

    // Sanitized: neither the script nor the handler ran, and neither is in the DOM.
    await expect(markdownBody(page).locator('script')).toHaveCount(0);
    expect(await page.evaluate(() => (window as unknown as Record<string, unknown>).__e2eMdPwned)).toBeUndefined();
    expect(dialogs).toEqual([]);

    // A document-relative image loads from the same host; a remote one is not fetched.
    const pixel = markdownBody(page).locator('img[alt="pixel"]');
    await expect.poll(() => pixel.evaluate((img: HTMLImageElement) => img.complete && img.naturalWidth), { timeout: 15_000 }).toBe(1);
    await expect(markdownBody(page).locator('img[alt="tracker"]')).not.toHaveAttribute('src', /.+/);

    // Raw source on demand, and the script is still only text.
    await viewerLayer(page).getByRole('button', { name: 'Raw' }).click();
    const raw = viewerLayer(page).locator('.markdown-raw');
    await expect(raw).toContainText('$E=mc^2$');
    await expect(raw).toContainText('<script>window.__e2eMdPwned = true</script>');
    await expect(viewerLayer(page).locator('script')).toHaveCount(0);
    await viewerLayer(page).getByRole('button', { name: 'Rendered' }).click();
    await expect(markdownBody(page).locator('h1')).toHaveText('Bifrost 🚀');

    await closeViewer(page);
  });

  test('links never navigate the app; a relative link opens the file beside the document', async ({ page }) => {
    await cdIntoDocs(page);
    await openViewer(page, 'README.md');
    await expect(markdownBody(page)).toBeVisible({ timeout: 15_000 });
    const appUrl = page.url();

    await markdownBody(page).getByRole('link', { name: 'outside' }).click();
    await page.waitForTimeout(500);
    expect(page.url()).toBe(appUrl);
    await expect(markdownBody(page)).toBeVisible();

    await markdownBody(page).getByRole('link', { name: 'next doc' }).click();
    await expect(markdownBody(page).locator('h1')).toHaveText('Other doc', { timeout: 15_000 });
    await expect(markdownViewer(page).locator('.file-name')).toHaveAttribute('title', join(docsDir, 'guide', 'other.md'));
    expect(page.url()).toBe(appUrl);

    await closeViewer(page);
  });

  test('a UTF-8 text file opens in the preview without mojibake', async ({ page }) => {
    await cdIntoDocs(page);
    await openViewer(page, 'notes.txt');

    const frame = viewerLayer(page).locator('iframe.viewer-iframe');
    await expect(frame).toBeVisible({ timeout: 15_000 });
    const body = viewerLayer(page).frameLocator('iframe.viewer-iframe').locator('body');
    await expect(body).toContainText('héllo → 世界 🚀', { timeout: 15_000 });
    await expect(body).toContainText('├── src');
    await expect(body).toContainText('e2e-text-tail-marker');
    await expect(body).not.toContainText('Ã');
    await expect(body).not.toContainText('â”');

    await closeViewer(page);
  });

  test('a relative path that does not exist still says not found', async ({ page }) => {
    await cdIntoDocs(page);
    await openViewer(page, 'no-such-file.md');

    await expect(viewerError(page)).toBeVisible({ timeout: 10_000 });
    await expect(viewerError(page)).toHaveText(/not found/i);
    await expect(markdownViewer(page)).toHaveCount(0);
  });
});
