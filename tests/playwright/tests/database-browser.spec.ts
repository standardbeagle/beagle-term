// e2e: windows: drives WSL
import { test, expect, type BrowserContext, type Locator, type Page } from '@playwright/test';
import {
  checkSshFixture,
  checkWorkspaceServer,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  gotoApp,
  gotoAppWithConnection,
  isWindows,
  runCommand,
  textarea,
} from '../fixtures';
import {
  cleanupSqliteDatabase,
  installDbSocketCapture,
  invokeDb,
  seedSqliteDatabase,
  type DbChannel,
} from '../fixtures/database-capability';

/**
 * The read-only SQLite browser, end to end: `/db <path>` (or a listing row's "Database" action)
 * → overlayManager.openDatabase → DatabaseBrowser → db:connect / db:schema / db:query / db:close
 * through rpc.ts → DbMessageHandler → DbProxy → the session's bridge → the daemon's DbRpcHandler.
 *
 * database-capability.spec.ts proves the wire contract by speaking db:* directly; this proves the
 * UI drives it: that the browser routes to the session that owns the prompt, renders the schema
 * and rows, surfaces the daemon's allowlisted rejection for a write, and releases the daemon's
 * connection on close. The seed is the parity fixture's (table `parity` + view `parity_view`,
 * rows id=2 'second' and id=MAX 'parity-text'), under this spec's own file name.
 *
 * Selectors come from the real components:
 *   OverlayStack.svelte     → .overlay-layer.database-layer
 *   DatabaseBrowser.svelte  → .database-browser, .db-sql, .db-run, .db-close, .db-result
 *   DatabaseSchema.svelte   → .db-table-button
 *   ObjectTable.svelte      → .object-table-wrapper .action-btn[title=...]
 */

test.describe.configure({ mode: 'serial' });

const active = '.desktop-content:not(.hidden) ';
const DB_FILE = (channel: DbChannel) => `beagle-db-browser-e2e-${channel}.sqlite`;

const layer = (page: Page): Locator => page.locator(`${active}.overlay-layer.database-layer`);
const browser = (page: Page): Locator => layer(page).locator('.database-browser');
const tableButton = (page: Page, name: string): Locator =>
  browser(page).locator('.db-table-button', { hasText: new RegExp(`^${name}$`) });
const sqlEditor = (page: Page): Locator => browser(page).locator('textarea.db-sql');
const resultArea = (page: Page): Locator => browser(page).locator('.db-result');

interface DbReply {
  type: string;
  payload: {
    result?: { connectionId?: string; closed?: boolean } | null;
    error?: { kind?: string; message?: string } | null;
    [key: string]: unknown;
  };
}

/**
 * Record every db:*:result the backend sends to the app, so the test can learn the connection id
 * the browser was given and see the reply to its db:close — without reaching into component state.
 * Runs after installDbSocketCapture, so it wraps that capturing WebSocket.
 */
async function installDbReplyCapture(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const Wrapped = window.WebSocket;
    const replies: unknown[] = [];
    (window as unknown as { __beagleDbReplies: unknown[] }).__beagleDbReplies = replies;
    class RecordingWebSocket extends Wrapped {
      constructor(url: string | URL, protocols?: string | string[]) {
        super(url, protocols);
        this.addEventListener('message', (event) => {
          try {
            const message = JSON.parse(String(event.data)) as { type?: string };
            if (typeof message.type === 'string' && /^db:[a-z]+:result$/.test(message.type)) replies.push(message);
          } catch {
            // Not a Beagle message (Vite HMR).
          }
        });
      }
    }
    window.WebSocket = RecordingWebSocket;
  });
}

async function dbReplies(page: Page, type: string): Promise<DbReply[]> {
  return page.evaluate((t) =>
    ((window as unknown as { __beagleDbReplies?: DbReply[] }).__beagleDbReplies ?? [])
      .filter((reply) => reply.type === t), type);
}

/** The session-manager id db:* routes on for this channel; undefined routes to the local session. */
async function routingSessionId(page: Page, channel: DbChannel): Promise<string | undefined> {
  if (channel === 'local') return undefined;
  const id = await page.evaluate(() =>
    (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } })
      .__beagleDesktop?.activeSessionManagerId);
  expect(id, `${channel} session manager was not available`).toBeTruthy();
  return id;
}

async function openWithSlashCommand(page: Page, path: string): Promise<void> {
  const ta = textarea(page);
  await ta.fill(`/db "${path}"`);
  await ta.press('Enter');
  await expect(browser(page)).toBeVisible({ timeout: 10_000 });
}

async function expectSchema(page: Page): Promise<void> {
  await expect(tableButton(page, 'parity')).toBeVisible({ timeout: 30_000 });
  await expect(tableButton(page, 'parity_view')).toBeVisible();
}

function channelSuite(
  channel: DbChannel,
  availability: () => Promise<{ present: boolean; uri?: string }>,
) {
  test.describe(`database browser — ${channel}`, () => {
    let context: BrowserContext | undefined;
    let page: Page;
    let fixturePresent = false;
    let path: string | null = null;

    test.beforeAll(async ({ browser: pw }) => {
      test.setTimeout(180_000);
      const fixture = await availability();
      fixturePresent = fixture.present;
      if (!fixturePresent) return;
      context = await pw.newContext();
      page = await context.newPage();
      await installDbSocketCapture(page);
      await installDbReplyCapture(page);
      if (fixture.uri) await gotoAppWithConnection(page, fixture.uri);
      else await gotoApp(page);
      path = await seedSqliteDatabase(page, channel, DB_FILE(channel));
    });

    test.afterAll(async () => {
      if (fixturePresent && page) await cleanupSqliteDatabase(page, channel, DB_FILE(channel));
      await context?.close();
    });

    test('/db shows the schema, browses a table, runs a query, rejects a write, and releases on close', async () => {
      test.setTimeout(120_000);
      test.skip(!fixturePresent, `${channel} fixture is not configured`);
      test.skip(path === null, `${channel} host has no sqlite3 CLI to seed a fixture database`);

      await openWithSlashCommand(page, path!);
      await expectSchema(page);

      // A table click fills SELECT * FROM "parity" LIMIT 100 and runs it.
      await tableButton(page, 'parity').click();
      await expect(sqlEditor(page)).toHaveValue('SELECT * FROM "parity" LIMIT 100');
      await expect(resultArea(page).locator('tbody tr')).toHaveCount(2, { timeout: 15_000 });
      await expect(resultArea(page)).toContainText('parity-text');
      await expect(resultArea(page)).toContainText('second');

      // A custom SELECT, run with Ctrl+Enter.
      await sqlEditor(page).fill('SELECT label FROM parity WHERE id = 2');
      await sqlEditor(page).press('Control+Enter');
      await expect(resultArea(page).locator('tbody tr')).toHaveCount(1, { timeout: 15_000 });
      await expect(resultArea(page)).toContainText('second');
      await expect(resultArea(page)).not.toContainText('parity-text');

      // A write is refused by the daemon, and the refusal is shown — its allowlisted text.
      await sqlEditor(page).fill('DELETE FROM parity');
      await browser(page).locator('button.db-run').click();
      await expect(resultArea(page).locator('[role="alert"]'))
        .toContainText('Exactly one read-only SELECT statement is required.', { timeout: 15_000 });

      // Close: the overlay goes, db:close answers closed=true for the browser's connection, and
      // the daemon no longer holds it.
      const connects = await dbReplies(page, 'db:connect:result');
      const connectionId = connects[connects.length - 1]?.payload.result?.connectionId;
      expect(connectionId, 'the browser never received a connection id').toBeTruthy();

      await browser(page).locator('button.db-close').click();
      await expect(layer(page)).toHaveCount(0);
      await expect.poll(async () => (await dbReplies(page, 'db:close:result'))
        .some((reply) => reply.payload.result?.closed === true), { timeout: 15_000 }).toBe(true);

      const sessionId = await routingSessionId(page, channel);
      const after = await invokeDb<DbReply['payload']>(page, 'db:query', 'db:query:result', {
        connectionId,
        sql: 'SELECT 1',
        ...(sessionId ? { sessionId } : {}),
      });
      expect(after.error?.kind).toBe('connectionUnavailable');
    });

    test('a Get-ChildItem row for a .sqlite file offers "Database" and opens the browser', async () => {
      test.setTimeout(120_000);
      test.skip(!fixturePresent, `${channel} fixture is not configured`);
      test.skip(path === null, `${channel} host has no sqlite3 CLI to seed a fixture database`);

      await runCommand(page, `Get-ChildItem -LiteralPath '${path!.replace(/'/g, "''")}'`);
      const listing = page.locator(`${active}.object-table-wrapper`).last();
      await expect(listing).toBeVisible({ timeout: 15_000 });

      await listing.locator('.action-btn[title="Browse database (read-only)"]').first().click();
      await expect(browser(page)).toBeVisible({ timeout: 10_000 });
      await expectSchema(page);

      await browser(page).locator('button.db-close').click();
      await expect(layer(page)).toHaveCount(0);
    });
  });
}

channelSuite('local', async () => ({ present: true }));
channelSuite('wsl', async () => {
  if (!isWindows || !(await checkWslFixture()) || !(await checkWslSessionServer())) return { present: false };
  const distro = await getDefaultWslDistro();
  return distro ? { present: true, uri: `wsl://${distro}` } : { present: false };
});
channelSuite('ssh-fd', async () => {
  const ssh = await checkSshFixture();
  const server = ssh && (await checkWorkspaceServer());
  return server ? { present: true, uri: 'workspace://testuser@beagle-test-ssh' } : { present: false };
});
