// e2e: windows: failed on the Linux tier (run 2026-12-13), cause not yet known; investigate before moving
import { test, expect, type Page } from '@playwright/test';
import { closeAllSessions, gotoApp, runCommand, tabs, newTabButton, clickNewDesktop, statusMenu, textarea } from '../fixtures';

/**
 * E2E coverage for the FileTree capability (`filetree.*` bridge RPC).
 *
 * Per `.claude/rules/e2e-test-requirements.md`, any session-bridge feature needs E2E — unit tests
 * (FileTreeRpcHandlerTests / FileTreeProxyTests / filetree.test.ts) cover the handler, proxy, and
 * store in isolation, but nothing else proves the whole chain end-to-end:
 *
 *   capability advertisement → GUI store → tree render → live watch events updating the DOM
 *
 * A wire-name mismatch, a flushSync reactivity gap, or a bridge-routing regression would pass every
 * existing unit test and only surface here.
 *
 * The tree is mounted per-desktop inside `.desktop-content` behind the status bar's
 * status bar's ⋯ > Show file tree (WindowStatusBar.svelte). `openFileTree()` clicks it when the panel isn't
 * already open, then waits past the "Waiting for session…" placeholder for the real root listing.
 *
 * The spec is written against the components' real selectors:
 *   FileTree.svelte      → .filetree, .header .root-label, .body, .status, .status.error, .status.truncated
 *   FileTreeNode.svelte  → .node, .row(.dir), .twisty(.open), .name, .empty, .error-row
 */

const active = '.desktop-content:not(.hidden) ';

/** The root FileTree container within the active desktop. */
const fileTree = (page: Page) => page.locator(`${active}.filetree`);

/** All rendered tree rows (root + expanded descendants). */
const nodes = (page: Page) => page.locator(`${active}.filetree .node`);

/** A tree row for the entry whose visible name is exactly `name`. */
const rowByName = (page: Page, name: string) =>
  page.locator(`${active}.filetree .node`, { has: page.locator('.name', { hasText: new RegExp(`^${escapeRe(name)}$`) }) });

function escapeRe(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/**
 * Reveal the file tree panel for the active desktop via the status-bar toggle. Returns once the
 * real tree (not the "Waiting for session…" placeholder) has rendered its root listing or an
 * explicit empty/error state.
 */
async function openFileTree(page: Page): Promise<void> {
  const alreadyOpen = await fileTree(page).isVisible();
  if (!alreadyOpen) {
    await statusMenu(page, 'filetree');
  }
  await expect(fileTree(page)).toBeVisible({ timeout: 5_000 });

  // The placeholder shares the .filetree/.status shape while the session's cwd resolves; wait for
  // the real component (identified by its .header) before asserting on listing contents.
  await expect(fileTree(page).locator('.header')).toBeVisible({ timeout: 15_000 });
  await expect(fileTree(page).locator('.body, .status')).toBeVisible({ timeout: 10_000 });
}

test.beforeEach(async ({ page }) => {
  await gotoApp(page);
});

test('renders the root listing for a local session', async ({ page }) => {
  await openFileTree(page);
  // At least the root directory's immediate children render as tree rows.
  await expect(nodes(page).first()).toBeVisible({ timeout: 10_000 });
});

test('beside the work in a wide window, over it in a narrow one: the console keeps its width', async ({ page }) => {
  const consoleWidth = () => page.locator(`${active}.output-container`).first().evaluate((el) => el.getBoundingClientRect().width);
  await page.setViewportSize({ width: 960, height: 900 });
  const before = await consoleWidth();
  await openFileTree(page);
  await expect.poll(consoleWidth).toBe(before);
  // In front, not behind: a point in the middle of the tree is the tree's.
  expect(await fileTree(page).evaluate((el) => {
    const r = el.getBoundingClientRect();
    return !!document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2)?.closest('.filetree-panel');
  })).toBe(true);
  await page.setViewportSize({ width: 1600, height: 900 });
  const left = async () => (await page.locator(`${active}.output-container`).first().boundingBox())!.x;
  const treeRight = async () => { const b = (await fileTree(page).boundingBox())!; return b.x + b.width; };
  await expect.poll(async () => (await left()) >= (await treeRight()) - 1).toBe(true);
});

test("a row's menu is over a panel in front of the tree, not under it", async ({ page }) => {
  await page.setViewportSize({ width: 960, height: 900 });
  await openFileTree(page);
  await statusMenu(page, 'modules');
  const panel = page.locator('.modules-panel-container');
  await expect(panel).toBeVisible();
  const row = (await nodes(page).first().boundingBox())!;
  const edge = Math.min((await panel.boundingBox())!.x, row.x + row.width);
  await page.mouse.click(edge - 12, row.y + row.height / 2, { button: 'right' });
  const items = page.locator('.context-menu .context-menu-item');
  await expect(items.first()).toBeVisible();
  expect(await items.evaluateAll((all) => all.filter((el) => {
    const r = el.getBoundingClientRect();
    return [r.left + 4, r.left + r.width / 2, r.right - 4].some((x) => !el.contains(document.elementFromPoint(x, r.top + r.height / 2)));
  }).map((el) => el.textContent?.trim()))).toEqual([]);
  await page.keyboard.press('Escape');
  await expect(items).toHaveCount(0);
});

test('the panel opened last is in front: the ports, then the file tree opened over them', async ({ page }) => {
  await page.setViewportSize({ width: 600, height: 800 });
  const ports = page.locator('.desktop-content:not(.hidden) .ports-panel');
  const tree = page.locator('.desktop-content:not(.hidden) .filetree-panel');
  await statusMenu(page, 'ports');
  await expect(ports).toBeVisible();
  await openFileTree(page);
  /** Which of the two has the point in the middle of what they share. */
  const inFront = async () => {
    const a = (await ports.boundingBox())!;
    const b = (await tree.boundingBox())!;
    const left = Math.max(a.x, b.x);
    const right = Math.min(a.x + a.width, b.x + b.width);
    expect(right - left, 'the panels do not overlap').toBeGreaterThan(20);
    return page.evaluate(([x, y]) => {
      const at = document.elementFromPoint(x, y);
      return at?.closest('.ports-panel') ? 'ports' : at?.closest('.filetree-panel') ? 'files' : 'neither';
    }, [(left + right) / 2, a.y + a.height / 2]);
  };
  await expect.poll(inFront).toBe('files');
  await statusMenu(page, 'ports');
  await expect(ports).toHaveCount(0);
  await statusMenu(page, 'ports');
  await expect(ports).toBeVisible();
  await expect.poll(inFront).toBe('ports');

  // Between 1100 and 1400 px the tree is beside the work, and with a wide rail and the dock out they still meet.
  await page.setViewportSize({ width: 1200, height: 800 });
  const work = (await page.locator('.desktop-content:not(.hidden)').boundingBox())!.width;
  await page.addStyleTag({ content: `.filetree-panel { width: ${Math.round(work) - 200}px !important; }` });
  await expect.poll(inFront).toBe('ports');
  await tree.getByTestId('filetree-close').evaluate((el) => (el as HTMLElement).click());
  await openFileTree(page);
  await expect.poll(inFront).toBe('files');
});

test('the ports list lies over the work beside another panel, and in front when it is opened last or a port asks', async ({ page }) => {
  const ports = page.locator(`${active}.ports-panel`);
  const modules = page.locator('.modules-panel-container');
  const consoleWidth = () => page.locator(`${active}.output-container`).first().evaluate((el) => el.getBoundingClientRect().width);
  /** Which panel has the middle of the ports list. */
  const inFront = () => ports.evaluate((el) => {
    const r = el.getBoundingClientRect();
    const at = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
    return at?.closest('.ports-panel') ? 'ports' : at?.closest('.modules-panel-container') ? 'modules' : 'neither';
  });
  await page.setViewportSize({ width: 1200, height: 900 });
  const before = await consoleWidth();
  await statusMenu(page, 'modules');
  await expect(modules).toBeVisible();
  await statusMenu(page, 'ports');
  await expect(ports).toBeVisible();
  await expect.poll(inFront).toBe('ports');
  expect(await consoleWidth()).toBe(before);

  await page.setViewportSize({ width: 960, height: 900 });
  await statusMenu(page, 'modules');
  await expect(modules).toHaveCount(0);
  await statusMenu(page, 'modules');
  await expect.poll(inFront).toBe('modules');
  // As the daemon reports a program that listens on a port nothing is remembered about.
  await page.evaluate(async () => {
    const { messageBridge } = (await import('/src/lib/stores/messages.ts' as string)) as { messageBridge: { handleIncomingMessage(m: unknown): void } };
    messageBridge.handleIncomingMessage({ type: 'forward:detected', payload: {
      sessionManagerId: 'sm-narrow', host: 'example-host', remotePort: 4321, protocol: 'tcp', policy: 'ask', active: false
    } });
  });
  await page.getByTestId('status-port-prompt').click();
  await expect.poll(inFront).toBe('ports');
});

/** Absolute root path shown in the tree header. */
async function treeRootPath(page: Page): Promise<string> {
  const rootPath = (await fileTree(page).locator('.header .root-label').getAttribute('title'))?.trim();
  expect(rootPath, 'file tree must expose its root path via the header title').toBeTruthy();
  return rootPath!;
}

/**
 * Create a directory with one child file inside the watched root and wait for the live watch to
 * surface its row. The first pre-existing dir in an arbitrary root may legitimately be empty (or
 * access-denied), so expand assertions need a fixture whose contents are known.
 */
async function createDirFixture(page: Page, rootPath: string, dirName: string, childName: string): Promise<void> {
  await runCommand(
    page,
    `New-Item -ItemType Directory -Path (Join-Path '${rootPath}' '${dirName}') | Out-Null; ` +
      `New-Item -ItemType File -Path (Join-Path (Join-Path '${rootPath}' '${dirName}') '${childName}') | Out-Null`
  );
  await expect(rowByName(page, dirName).first()).toBeVisible({ timeout: 15_000 });
}

async function removeDirFixture(page: Page, rootPath: string, dirName: string): Promise<void> {
  await runCommand(page, `Remove-Item -Recurse -Force (Join-Path '${rootPath}' '${dirName}')`);
}

test('expanding a directory shows its children', async ({ page }) => {
  await openFileTree(page);
  const rootPath = await treeRootPath(page);
  const dirName = `e2e-filetree-dir-${Date.now()}`;
  const childName = `kid-${Date.now()}.txt`;
  await createDirFixture(page, rootPath, dirName, childName);

  const dirRow = rowByName(page, dirName).locator('.row.dir').first();
  await dirRow.click();

  // Twisty rotates open and the child level lazy-loads (filetree.list → listResult → DOM).
  await expect(dirRow.locator('.twisty.open')).toBeVisible({ timeout: 5_000 });
  await expect(rowByName(page, childName).first()).toBeVisible({ timeout: 10_000 });

  await removeDirFixture(page, rootPath, dirName);
});

test('creating a file on disk while a directory is watched updates the DOM (debounced)', async ({ page }) => {
  await openFileTree(page);

  // The tree root path is shown in the header's title. Create a uniquely-named file *inside* that
  // watched directory via the session, then assert the live filetree.event re-list surfaces it.
  const rootLabel = fileTree(page).locator('.header .root-label');
  const rootPath = (await rootLabel.getAttribute('title'))?.trim();
  expect(rootPath, 'file tree must expose its root path via the header title').toBeTruthy();

  const marker = `e2e-filetree-${Date.now()}.txt`;
  // Join with the session's own path rules (works for Windows + POSIX backends).
  await runCommand(page, `New-Item -ItemType File -Path (Join-Path '${rootPath}' '${marker}') | Out-Null`);

  // The server-side FileSystemWatcher debounces ~150ms then emits filetree.event; the store
  // re-lists the watched dir; the node appears. Generous timeout absorbs debounce + round-trip.
  await expect(rowByName(page, marker)).toBeVisible({ timeout: 15_000 });

  // Cleanup so reruns stay deterministic.
  await runCommand(page, `Remove-Item -Force (Join-Path '${rootPath}' '${marker}')`);
  await expect(rowByName(page, marker)).toBeHidden({ timeout: 15_000 });
});

test('collapse then re-expand shows the children again', async ({ page }) => {
  await openFileTree(page);
  const rootPath = await treeRootPath(page);
  const dirName = `e2e-filetree-redir-${Date.now()}`;
  const childName = `kid-${Date.now()}.txt`;
  await createDirFixture(page, rootPath, dirName, childName);

  const dirRow = rowByName(page, dirName).locator('.row.dir').first();

  // Expand.
  await dirRow.click();
  await expect(dirRow.locator('.twisty.open')).toBeVisible({ timeout: 5_000 });
  await expect(rowByName(page, childName).first()).toBeVisible({ timeout: 10_000 });

  // Collapse — children disappear, watch is released.
  await dirRow.click();
  await expect(dirRow.locator('.twisty.open')).toBeHidden({ timeout: 5_000 });
  await expect(rowByName(page, childName)).toHaveCount(0, { timeout: 5_000 });

  // Re-expand — children render again (re-list on re-expand, cache pruned on unwatch).
  await dirRow.click();
  await expect(dirRow.locator('.twisty.open')).toBeVisible({ timeout: 5_000 });
  await expect(rowByName(page, childName).first()).toBeVisible({ timeout: 10_000 });

  await removeDirFixture(page, rootPath, dirName);
});

/** Create a second local desktop and make it active (same pattern as desktop-lifecycle.spec.ts). */
async function createSecondDesktop(page: Page): Promise<void> {
  await clickNewDesktop(page);
  await expect(tabs(page)).toHaveCount(2, { timeout: 10_000 });
  await tabs(page).nth(1).click();
  await expect(tabs(page).nth(1)).toHaveClass(/active/);
  const autocomplete = page.locator('.autocomplete-input');
  if (await autocomplete.isVisible({ timeout: 3_000 }).catch(() => false)) {
    await autocomplete.fill('local');
    await autocomplete.press('Enter');
  }
}

async function switchTo(page: Page, index: number): Promise<void> {
  await tabs(page).nth(index).click();
  await expect(tabs(page).nth(index)).toHaveClass(/active/);
}

test("a row's menu closes when another desktop comes to the front", async ({ page }) => {
  await createSecondDesktop(page);
  await switchTo(page, 0);
  await openFileTree(page);
  await nodes(page).first().click({ button: 'right' });
  const items = page.locator('.context-menu .context-menu-item');
  await expect(items.first()).toBeVisible();
  await page.keyboard.press('Control+ArrowRight');
  await expect(tabs(page).nth(1)).toHaveClass(/active/);
  await expect(items).toHaveCount(0);
});

// Mandatory per .claude/rules/test-multi-desktop.md: session-touching features need a two-desktop
// test. Guards the watch-refcount/teardown class of bug — desktop B's tree lifecycle (cd re-roots
// it, i.e. keyed remount + unwatch of B's old root) must not blank or kill desktop A's live tree.
test('desktop A tree stays live after desktop B changes directory', async ({ page }) => {
  await openFileTree(page);
  const rootPath = await treeRootPath(page);
  await expect(nodes(page).first()).toBeVisible({ timeout: 10_000 });

  // Second desktop (FS panel is a global toggle, so it gets its own tree), then re-root its tree
  // by changing directory — this tears down B's old-root watch on a key that may be shared with A.
  await createSecondDesktop(page);
  await runCommand(page, 'Set-Location $env:TEMP');

  // Back to desktop 1: same root, still listing.
  await switchTo(page, 0);
  await expect(fileTree(page).locator('.header .root-label')).toHaveAttribute('title', rootPath, {
    timeout: 10_000,
  });
  await expect(nodes(page).first()).toBeVisible({ timeout: 10_000 });

  // ...and still receiving live watch events (the watch was not torn down by B's remount).
  const marker = `e2e-filetree-md-${Date.now()}.txt`;
  await runCommand(page, `New-Item -ItemType File -Path (Join-Path '${rootPath}' '${marker}') | Out-Null`);
  await expect(rowByName(page, marker).first()).toBeVisible({ timeout: 15_000 });
  await runCommand(page, `Remove-Item -Force (Join-Path '${rootPath}' '${marker}')`);
  await expect(rowByName(page, marker)).toHaveCount(0, { timeout: 15_000 });
});

test('rapid expand→collapse leaves no error and a consistent tree (watch-leak race)', async ({ page }) => {
  await openFileTree(page);

  const firstDir = page.locator(`${active}.filetree .row.dir`).first();
  await firstDir.waitFor({ state: 'visible', timeout: 10_000 });

  // Expand and immediately collapse, straddling the in-flight filetree.list — the frontend
  // regression this guards is a watch started after the collapse already unwatched. From the DOM
  // side we assert the node settles collapsed with no error surfaced.
  await firstDir.click();
  await firstDir.click();

  await expect(firstDir.locator('.twisty.open')).toBeHidden({ timeout: 5_000 });
  await expect(fileTree(page).locator('.status.error, .error-row')).toHaveCount(0);

  // A subsequent clean expand still works (the tree is not wedged by the race).
  await firstDir.click();
  await expect(firstDir.locator('.twisty.open')).toBeVisible({ timeout: 5_000 });
});

test('the tree follows what is in front: a terminal\'s own folder, then the console\'s', async ({ page }) => {
  const rows = page.locator('.children[data-active] [data-testid="process-row"]');
  await openFileTree(page);
  const started = await treeRootPath(page);
  await textarea(page).fill('/tile pwsh -NoLogo -NoProfile');
  await textarea(page).press('Enter');
  await expect(page.locator(`${active}.xterm`).last()).toBeVisible({ timeout: 30_000 });
  await expect(rows).toHaveCount(2, { timeout: 15_000 });
  await expect.poll(() => treeRootPath(page), { timeout: 15_000 }).toBe(started);
  await expect(nodes(page).first(), 'the terminal\'s folder is named but its files are not shown').toBeVisible({ timeout: 15_000 });

  // The console moves on; the terminal stays where it was started.
  await rows.filter({ has: page.getByTestId('console-icon') }).first().click();
  await runCommand(page, 'Set-Location ([IO.Path]::GetTempPath())');
  await expect.poll(() => treeRootPath(page), { timeout: 15_000 }).not.toBe(started);
  await rows.last().click();
  await expect.poll(() => treeRootPath(page), { timeout: 15_000 }).toBe(started);
  await expect(fileTree(page)).not.toContainText('Waiting for session');
});

// The terminal above stays in front of the shared desktop otherwise, and the next spec finds no command input.
test.afterAll(() => closeAllSessions());
