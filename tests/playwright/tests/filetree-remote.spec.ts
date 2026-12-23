// e2e: windows: drives WSL
import { test, expect, type Page, type BrowserContext } from '@playwright/test';
import {
  gotoApp,
  gotoAppWithConnection,
  runCommand,
  isWindows,
  checkWslFixture,
  getDefaultWslDistro,
  checkWslSessionServer,
  checkSshFixture,
  checkWorkspaceServer, statusMenu} from '../fixtures';

/**
 * Phase 2d DoD gate: the `filetree` capability must behave IDENTICALLY across all three session
 * channels — local PowerShell, WSL, and SSH workspace. "Uniform" is defined operationally here:
 * the SAME assertion function is run against each channel's page, so any per-host divergence in the
 * bridge RPC path (capability advertisement, list/stat/watch routing, event fan-out) fails the gate.
 *
 * The local channel is covered in depth by filetree.spec.ts; this spec's job is the cross-channel
 * matrix: [local, wsl, ssh] × [list, stat, watch], one assertion helper shared by every cell.
 *
 * Fail-not-skip (per .claude/rules/e2e-test-requirements.md and the object-navigator-remote pattern):
 *   - Fixture ABSENT (no WSL distro with pwsh / session server not deployed / SSH container down or
 *     no workspace-server) → the channel's tests skip VISIBLY.
 *   - Fixture PRESENT but the channel errors (connection fails, capability never advertises, a
 *     behavior throws) → the test FAILS. A present fixture is never silently skipped on error: the
 *     connection is awaited in beforeAll WITHOUT a try/catch, so a failure faults the whole channel.
 *
 * Selectors mirror the real components (see filetree.spec.ts): FileTree.svelte → .filetree,
 * .header .root-label, .body, .status(.error); FileTreeNode.svelte → .node, .name.
 * The `stat` behavior has no dedicated UI surface (FileTree.svelte never calls fileTreeStore.stat),
 * so it is driven at the store level through the browser via the DEV-only window.__beagleFileTreeStore
 * handle — the same store the UI uses, over the page's own connection, exercising the real bridge RPC.
 */

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) ';

/** The root FileTree container within the active desktop. */
const fileTree = (page: Page) => page.locator(`${active}.filetree`);

/** All rendered tree rows (root + expanded descendants). */
const nodes = (page: Page) => page.locator(`${active}.filetree .node`);

function escapeRe(s: string): string {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

/** A tree row for the entry whose visible name is exactly `name`. */
const rowByName = (page: Page, name: string) =>
  page.locator(`${active}.filetree .node`, {
    has: page.locator('.name', { hasText: new RegExp(`^${escapeRe(name)}$`) }),
  });

/**
 * Reveal the file tree for the active desktop via the status-bar toggle and wait past the
 * "Waiting for session…" placeholder for the real tree (identified by its .header) to render its
 * root listing or an explicit empty/error state. Idempotent — a no-op click guard makes it safe to
 * call at the top of every behavior test on a shared page.
 */
async function openFileTree(page: Page): Promise<void> {
  const alreadyOpen = await fileTree(page).isVisible();
  if (!alreadyOpen) {
    await statusMenu(page, 'filetree');
  }
  await expect(fileTree(page)).toBeVisible({ timeout: 5_000 });
  await expect(fileTree(page).locator('.header')).toBeVisible({ timeout: 20_000 });
  await expect(fileTree(page).locator('.body, .status')).toBeVisible({ timeout: 15_000 });
}

/** Absolute root path the tree is showing (header title), asserted present. */
async function treeRootPath(page: Page): Promise<string> {
  const rootPath = (await fileTree(page).locator('.header .root-label').getAttribute('title'))?.trim();
  expect(rootPath, 'file tree must expose its root path via the header title').toBeTruthy();
  return rootPath!;
}

// ── Shared, channel-agnostic behavior assertions ────────────────────────────────
// Each of these is THE definition of the behavior. Running the identical function against every
// channel's page is what makes "uniform across local + WSL + SSH" literal rather than aspirational.

/** list: the root directory's immediate children render as tree rows. */
async function assertListRendersRoot(page: Page): Promise<void> {
  await expect(nodes(page).first()).toBeVisible({ timeout: 15_000 });
}

/**
 * stat: describe a single path via the `filetree.stat` RPC, driven at the store level (no UI
 * surface). Two invariants, identical on every host:
 *   - an existing directory (the tree root) → found=true, kind="dir", a non-empty ISO mtime, no error
 *   - a non-existent path → found=false, entry=null, and NOT an error (a missing path is not a failure)
 */
async function assertStatBehavior(page: Page): Promise<void> {
  const smId = await fileTree(page).getAttribute('data-sm-id');
  expect(smId, 'filetree must expose its sessionManagerId (data-sm-id) for store-level stat').toBeTruthy();
  const rootPath = await treeRootPath(page);

  const result = await page.evaluate(
    async ({ smId, rootPath }) => {
      const store = (window as unknown as { __beagleFileTreeStore?: {
        stat: (smId: string, path: string) => Promise<{
          entry: { kind: string; mtime: string; size: number } | null;
          found: boolean;
          error?: string | null;
        }>;
      } }).__beagleFileTreeStore;
      if (!store) return { error: 'window.__beagleFileTreeStore not exposed (frontend not in DEV build?)' };
      const existing = await store.stat(smId, rootPath);
      const bogus = rootPath.replace(/[/\\]+$/, '') + '/__beagle_stat_missing_' + Date.now();
      const missing = await store.stat(smId, bogus);
      return { existing, missing };
    },
    { smId: smId!, rootPath }
  );

  expect(result.error, result.error ?? undefined).toBeFalsy();
  const { existing, missing } = result as Exclude<typeof result, { error: string }> & {
    existing: { entry: { kind: string; mtime: string } | null; found: boolean; error?: string | null };
    missing: { entry: unknown; found: boolean; error?: string | null };
  };

  // Existing directory (the watched root).
  expect(existing.found).toBe(true);
  expect(existing.error ?? null).toBeNull();
  expect(existing.entry).toBeTruthy();
  expect(existing.entry!.kind).toBe('dir');
  expect(typeof existing.entry!.mtime).toBe('string');
  expect(existing.entry!.mtime.length).toBeGreaterThan(0);

  // Missing path — found=false, null entry, and explicitly NOT an error.
  expect(missing.found).toBe(false);
  expect(missing.entry).toBeNull();
  expect(missing.error ?? null).toBeNull();
}

/**
 * watch: a filesystem change inside the watched root surfaces live in the DOM (debounced server
 * event → store re-list → node appears), then removing it makes the node disappear. Cross-platform
 * path join via the session's own PowerShell so it works on Windows + POSIX backends alike.
 */
async function assertWatchUpdatesDom(page: Page): Promise<void> {
  const rootPath = await treeRootPath(page);
  const marker = `e2e-ftr-${Date.now()}.txt`;
  await runCommand(page, `New-Item -ItemType File -Path (Join-Path '${rootPath}' '${marker}') | Out-Null`);
  await expect(rowByName(page, marker)).toBeVisible({ timeout: 15_000 });
  await runCommand(page, `Remove-Item -Force (Join-Path '${rootPath}' '${marker}')`);
  await expect(rowByName(page, marker)).toBeHidden({ timeout: 15_000 });
}

// The behavior matrix — one row per behavior, run verbatim against each channel below.
const behaviors: { name: string; run: (page: Page) => Promise<void> }[] = [
  { name: 'list — renders the root listing', run: assertListRendersRoot },
  { name: 'stat — metadata + missing-path semantics (store level)', run: assertStatBehavior },
  { name: 'watch — a filesystem change updates the DOM', run: assertWatchUpdatesDom },
];

// ── Channel: local PowerShell ───────────────────────────────────────────────────

test.describe('filetree uniform — local channel', () => {
  let context: BrowserContext;
  let page: Page;

  test.beforeAll(async ({ browser }) => {
    context = await browser.newContext();
    page = await context.newPage();
    await gotoApp(page); // local session is always available where the backend runs
  });

  test.afterAll(async () => {
    await context?.close();
  });

  for (const b of behaviors) {
    test(b.name, async () => {
      await openFileTree(page);
      await b.run(page);
    });
  }
});

// ── Channel: WSL ────────────────────────────────────────────────────────────────

test.describe('filetree uniform — WSL channel', () => {
  let context: BrowserContext | undefined;
  let page: Page;
  let fixturePresent = false;

  test.beforeAll(async ({ browser }) => {
    // Cold WSL bootstrap (session-server deploy + runspace warm-up) can exceed the 30s default
    // hook cap; give the first connect a generous budget so a slow-but-healthy channel isn't
    // faulted as a timeout.
    test.setTimeout(150_000);
    if (!isWindows) return; // WSL is Windows-only; fixture absent elsewhere
    const wslAvailable = await checkWslFixture();
    const distro = wslAvailable ? await getDefaultWslDistro() : null;
    const serverDeployed = await checkWslSessionServer();
    fixturePresent = !!(wslAvailable && distro && serverDeployed);
    if (!fixturePresent) return;

    context = await browser.newContext();
    page = await context.newPage();
    // Fixture present ⇒ a connection failure is a REAL channel error. No try/catch: let it fault the
    // channel (fail-not-skip) rather than masquerading a broken WSL bridge as an absent fixture.
    await gotoAppWithConnection(page, `wsl://${distro}`);
  });

  test.afterAll(async () => {
    await context?.close();
  });

  for (const b of behaviors) {
    test(b.name, async () => {
      test.skip(
        !fixturePresent,
        'WSL fixture absent (no WSL distro with pwsh, or session server not deployed — run scripts/deploy-dev-session-server.sh)'
      );
      await openFileTree(page);
      await b.run(page);
    });
  }
});

// ── Channel: SSH workspace (SSH transport + SessionServer) ───────────────────────
// The filetree capability rides the SessionServer bridge, so the SSH channel is the workspace URI
// (SSH + server), gated on checkWorkspaceServer — a bare ssh:// with no server advertises no
// capability. This is the same connection connections.spec.ts / setupSshWorkspaceSession use.

test.describe('filetree uniform — SSH channel', () => {
  let context: BrowserContext | undefined;
  let page: Page;
  let fixturePresent = false;

  test.beforeAll(async ({ browser }) => {
    // Cold SSH workspace connect (session-server handshake + remote runspace warm-up over the SSH
    // exec channel) routinely exceeds the 30s default hook cap; give the first connect a generous
    // budget so a slow-but-healthy channel isn't faulted as a timeout.
    test.setTimeout(150_000);
    const sshAvailable = await checkSshFixture();
    const serverDeployed = sshAvailable ? await checkWorkspaceServer() : false;
    fixturePresent = sshAvailable && serverDeployed;
    if (!fixturePresent) return;

    context = await browser.newContext();
    page = await context.newPage();
    // Fixture present ⇒ connection failure is a real channel error (fail-not-skip). No try/catch.
    await gotoAppWithConnection(page, 'workspace://testuser@beagle-test-ssh');
  });

  test.afterAll(async () => {
    await context?.close();
  });

  for (const b of behaviors) {
    test(b.name, async () => {
      test.skip(
        !fixturePresent,
        'SSH workspace fixture absent (beagle-test-ssh container down, or workspace-server not deployed — run ./scripts/build.sh)'
      );
      await openFileTree(page);
      await b.run(page);
    });
  }
});
