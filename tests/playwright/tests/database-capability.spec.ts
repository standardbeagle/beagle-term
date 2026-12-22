// e2e: windows: drives WSL
import { test, expect, type BrowserContext, type Page } from '@playwright/test';
import {
  checkNoDotnetFixture,
  checkSshFixture,
  checkWorkspaceServer,
  checkWslFixture,
  checkWslSessionServer,
  getDefaultWslDistro,
  gotoApp,
  gotoAppWithConnection,
  isWindows,
} from '../fixtures';
import {
  cleanupSqliteDatabase,
  installDbSocketCapture,
  invokeDb,
  seedSqliteDatabase,
  SEED_BLOB_BYTES,
  SEED_MAX_INT,
  type DbChannel,
} from '../fixtures/database-capability';

test.describe.configure({ mode: 'serial' });

interface DbResponse {
  [key: string]: unknown;
  result?: {
    connectionId?: string;
    columns?: { name: string }[];
    rows?: { values: Record<string, unknown>[] }[];
    tables?: { name: string; columns: { name: string }[] }[];
  } | null;
  error?: { kind?: string; message?: string } | null;
}

/**
 * The ONE shared parity scenario. Identical typed connect/query/schema assertions regardless of
 * which transport carries the SQLite capability — only the seed host + session routing differ.
 */
async function runDbParity(page: Page, channel: DbChannel, path: string): Promise<void> {
  // Read through the app's own debug hook. A dynamic import() of desktop.svelte.ts loads a
  // SECOND module instance with no state, so every remote channel read undefined.
  const sessionId = channel === 'local' ? undefined : await page.evaluate(() =>
    (window as unknown as { __beagleDesktop?: { activeSessionManagerId?: string } })
      .__beagleDesktop?.activeSessionManagerId);
  if (channel !== 'local') {
    expect(sessionId, `${channel} session manager was not available`).toBeTruthy();
  }

  const db = (requestType: string, payload: Record<string, unknown> = {}) =>
    invokeDb<DbResponse>(page, requestType, `${requestType}:result`, {
      ...payload,
      ...(sessionId ? { sessionId } : {}),
    });

  // ── connect ────────────────────────────────────────────────────────────────
  const connected = await db('db:connect', { path });
  expect(connected.error, `[${channel}] connect failed: ${JSON.stringify(connected.error)}`).toBeFalsy();
  const connectionId = connected.result?.connectionId;
  expect(connectionId, `[${channel}] no connectionId`).toBeTruthy();

  // ── typed values: null, lossless integer, text, bounded/truncated BLOB ───────
  const query = await db('db:query', {
    connectionId,
    sql: 'SELECT id, label, note, payload FROM parity ORDER BY id',
    maxRows: 10,
  });
  expect(query.error, `[${channel}] query failed: ${JSON.stringify(query.error)}`).toBeFalsy();
  expect(query.result?.columns?.map((c) => c.name)).toEqual(['id', 'label', 'note', 'payload']);

  const rows = query.result?.rows ?? [];
  expect(rows.length).toBe(2);

  // ORDER BY id → row 0 is id=2, row 1 is id=MAX.
  const first = rows[0].values as Array<Record<string, unknown>>;
  expect(first[0].integerValue).toBe('2');
  expect(first[3].kind).toBe('Null'); // NULL blob column

  const second = rows[1].values as Array<Record<string, unknown>>;
  expect(second[0].integerValue).toBe(SEED_MAX_INT); // lossless integer
  expect(second[1].textValue).toBe('parity-text'); // text
  expect(second[2].kind).toBe('Null'); // NULL note
  const blob = second[3].blobValue as { byteLength: number; truncated: boolean };
  expect(blob.byteLength).toBe(SEED_BLOB_BYTES);
  expect(blob.truncated).toBe(true); // bounded/truncated

  // ── deterministic tables/views/columns ──────────────────────────────────────
  const schema = await db('db:schema', { connectionId });
  expect(schema.error, `[${channel}] schema failed: ${JSON.stringify(schema.error)}`).toBeFalsy();
  const tables = schema.result?.tables ?? [];
  expect(tables.map((t) => t.name)).toEqual(['parity', 'parity_view']);
  expect(tables[0].columns.map((c) => c.name)).toEqual(['id', 'label', 'note', 'payload']);
  expect(tables[1].columns.map((c) => c.name)).toEqual(['id', 'label']);

  // ── invalid write / multi-statement requests rejected identically ────────────
  for (const bad of [
    'INSERT INTO parity(id) VALUES (99)',
    "UPDATE parity SET label = 'x'",
    'DELETE FROM parity',
    'SELECT 1; SELECT 2',
    'PRAGMA user_version',
  ]) {
    const rejected = await db('db:query', { connectionId, sql: bad });
    expect(rejected.error, `[${channel}] expected rejection for: ${bad}`).toBeTruthy();
  }
}

function channelSuite(
  channel: DbChannel,
  availability: () => Promise<{ present: boolean; uri?: string }>,
) {
  test.describe(`db capability — ${channel}`, () => {
    let context: BrowserContext | undefined;
    let page: Page;
    let fixturePresent = false;

    test.beforeAll(async ({ browser }) => {
      test.setTimeout(180_000);
      const fixture = await availability();
      fixturePresent = fixture.present;
      if (!fixturePresent) return;
      context = await browser.newContext();
      page = await context.newPage();
      await installDbSocketCapture(page);
      // Once configured, connection/capability errors deliberately escape this hook and fail.
      if (fixture.uri) await gotoAppWithConnection(page, fixture.uri);
      else await gotoApp(page);
    });

    test.afterAll(async () => context?.close());

    test('same seeded connect/query/schema parity contract', async () => {
      test.setTimeout(120_000);
      test.skip(!fixturePresent, `${channel} fixture is not configured`);

      const path = await seedSqliteDatabase(page, channel);
      test.skip(path === null, `${channel} host has no sqlite3 CLI to seed a fixture database`);
      try {
        await runDbParity(page, channel, path!);
      } finally {
        await cleanupSqliteDatabase(page, channel);
      }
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
channelSuite('ssh-sc', async () => {
  const present = await checkNoDotnetFixture();
  return present ? { present: true, uri: 'workspace://testuser@beagle-test-ssh-nodotnet' } : { present: false };
});
