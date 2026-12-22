// e2e: windows: branches on win32
import type { Page } from '@playwright/test';
import { test, expect } from '@playwright/test';
import { waitForSession, checkSshFixture, checkWorkspaceServer, closeAllSessions } from '../fixtures';

/**
 * Two hosts asking for a credential at once each get their own, EMPTY field, and each answer goes
 * to the request it was typed for.
 *
 * The bug: the credential dialog was one component instance reused as the queue advanced, so the
 * password typed for the first host sat pre-filled in the second host's prompt, one click from
 * being sent there. The window has to be connecting to both hosts at the same moment for it to
 * show, so both connects are started from the page before either question is answered.
 *
 * Hosts: the auth matrix's password-only host (2223, password) and its passphrase-key host (2228,
 * key passphrase): the fixture has one password-only server, and the passphrase host raises the
 * same dialog for a different host, which is the case that matters.
 */

const PASSWORD_URI = 'workspace://testuser@beagle-test-ssh-password';
const PASSPHRASE_URI = 'workspace://testuser@beagle-test-ssh-passphrase';

interface Asked { requestId: string; prompt: string; connectionKey?: string | null; hostLabel?: string | null }

async function portOpen(port: number): Promise<boolean> {
  const { execSync } = await import('child_process');
  const probe = `timeout 2 bash -c 'echo > /dev/tcp/localhost/${port}'`;
  try {
    execSync(process.platform === 'win32' ? `wsl bash -c "${probe} 2>/dev/null"` : probe, { stdio: 'ignore' });
    return true;
  } catch {
    return false;
  }
}

function credentialFor(asked: Asked): string {
  return /passphrase/i.test(asked.prompt) ? 'testphrase' : 'testpass';
}

/** Starts a connect to each URI from the page itself; the promises are left on window. */
async function startConnects(page: Page, uris: string[]): Promise<void> {
  await page.evaluate(async (list) => {
    const sm = (await import('/src/lib/stores/session-manager.svelte.ts' as string)) as {
      sessionManagerStore: {
        createSessionManager(kind: string, uri: string | null, cwd: undefined, key: unknown): Promise<{ sessionManagerId: string }>;
      };
      EPHEMERAL_SESSION: symbol;
    };
    (window as unknown as { __credConnects: Promise<unknown> }).__credConnects = Promise.allSettled(
      list.map((uri) => sm.sessionManagerStore.createSessionManager('ssh', uri, undefined, sm.EPHEMERAL_SESSION))
    );
  }, uris);
}

test.describe('Credential prompts for several hosts', () => {
  test.describe.configure({ mode: 'serial' });

  test('the second host\'s prompt is empty, and each answer reaches only its own request', async ({ browser }) => {
    test.setTimeout(300_000);
    const ready =
      (await checkSshFixture()) && (await portOpen(2223)) && (await portOpen(2228)) && (await checkWorkspaceServer());
    test.skip(!ready, 'SSH auth-matrix fixtures (password :2223, passphrase :2228) not running');

    await closeAllSessions();
    const context = await browser.newContext();
    const page = await context.newPage();
    const asked: Asked[] = [];
    const answers: { requestId: string; hasCredential: boolean }[] = [];
    page.on('websocket', (ws) => {
      ws.on('framereceived', ({ payload }) => {
        try {
          const msg = JSON.parse(String(payload));
          if (msg?.type === 'auth:required' && !asked.some((a) => a.requestId === msg.payload.requestId)) {
            asked.push(msg.payload);
          }
        } catch { /* not JSON */ }
      });
      ws.on('framesent', ({ payload }) => {
        try {
          const msg = JSON.parse(String(payload));
          if (msg?.type === 'auth:response') {
            answers.push({ requestId: msg.payload.requestId, hasCredential: typeof msg.payload.credential === 'string' });
          }
        } catch { /* not JSON */ }
      });
    });

    try {
      // A bare auto-session opens a local session: after closeAllSessions a plain '/' shows the
      // connection picker, which waitForSession never accepts.
      await waitForSession(page, '/?auto-session');
      await startConnects(page, [PASSWORD_URI, PASSPHRASE_URI]);

      // Both questions outstanding at once: that is what made the dialog get reused.
      await expect.poll(() => asked.length, { timeout: 180_000 }).toBe(2);

      const dialog = page.locator('[role="dialog"][aria-label="Authentication required"]');
      const field = dialog.locator('.credential-input');

      await expect(dialog).toBeVisible({ timeout: 20_000 });
      const firstId = await dialog.getAttribute('data-request-id');
      const first = asked.find((a) => a.requestId === firstId)!;
      const second = asked.find((a) => a.requestId !== firstId)!;
      expect(first, `dialog request ${firstId} is one the backend asked`).toBeTruthy();
      await expect(field).toHaveValue('');
      await expect(field).toHaveAttribute('autocomplete', 'new-password');

      await field.fill(credentialFor(first));
      await dialog.locator('.submit-btn').click();

      // The next question: its own request, its own host, and an EMPTY field.
      await expect(dialog).toHaveAttribute('data-request-id', second.requestId, { timeout: 20_000 });
      await expect(field).toHaveValue('');
      await expect(dialog).toContainText(second.prompt);

      await field.fill(credentialFor(second));
      await dialog.locator('.submit-btn').click();
      await expect(dialog).toHaveCount(0, { timeout: 20_000 });

      // One answer per request, in the order the dialogs showed them.
      expect(answers.map((a) => a.requestId)).toEqual([first.requestId, second.requestId]);

      // Each host accepted ITS credential: a secret routed to the wrong request would fail one.
      const results = (await page.evaluate(
        () => (window as unknown as { __credConnects: Promise<unknown> }).__credConnects
      )) as { status: string; value?: { sessionManagerId?: string }; reason?: unknown }[];
      expect(results).toHaveLength(2);
      for (const r of results) {
        expect(r.status, JSON.stringify(r)).toBe('fulfilled');
        expect(r.value?.sessionManagerId, JSON.stringify(r.value)).toBeTruthy();
      }
    } finally {
      await context.close();
      await closeAllSessions();
    }
  });
});
