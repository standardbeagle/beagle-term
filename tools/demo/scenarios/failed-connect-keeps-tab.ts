import type { Scenario } from '../lib/types';
import { ACTIVE } from '../lib/fixtures';
import { blocks, echoMarker, IDLE, stamp, toasts } from './_shared';

const FAULT = 'demo-injected: session daemon unreachable';

/**
 * The fix: a failed connect no longer takes the tab with it. desktop-restore.ts `connectProcess`
 * (restore) and desktop.svelte.ts `failPendingConnect` (live) keep the tab and its layout record,
 * mark it failed and offer a retry (CommandInput.svelte `[data-testid="connect-retry"]`); only a
 * stub this page just created, that never had a session or a transcript, is removed.
 *
 * HOW THE FAILURE IS PRODUCED — read this before trusting the video:
 * Part 1 injects it. Making a real, previously-working host unreachable means restarting the
 * session daemon or stopping WSL / a Docker fixture, which this tool must not do unasked. So the
 * page's own backend WebSocket is routed (Playwright `routeWebSocket`) and, while armed, the
 * `sm:connect` request the restore sends is answered with `sm:error` instead of reaching the
 * backend. That is the same reply a real refusal produces (rpc.ts matches it by correlationId),
 * and everything after it — keeping the tab, the retry, the history coming back — is the real
 * frontend and the real backend. What it does NOT cover is a backend that fails by itself.
 * Part 2 uses a REAL failure (a WSL distro that does not exist): the backend itself refuses the
 * connect, and the brand-new tab is kept with the same retry (process-state.svelte.ts
 * `createAndConnectProcess`). The fresh-stub REMOVAL branch of `failPendingConnect` is not
 * demonstrated: it is reached by workspace:error / session:error, not by a refused sm:connect.
 */
export const failedConnectKeepsTab: Scenario = {
  id: 'failed-connect-keeps-tab',
  title: 'A tab whose connect fails is kept, with a retry',
  summary:
    'A tab with history is reloaded while its connect is made to fail: the tab must stay, offer ' +
    'Retry, and get its history back when the retry succeeds. Then a brand-new tab is pointed ' +
    'at a WSL distro that does not exist: that real failure also keeps the tab, with Retry.',
  claim:
    'A restored tab whose connect fails is kept with a Retry affordance and recovers its ' +
    'history on retry, instead of being removed.',
  requires: ['local'],
  timeoutMs: 8 * 60_000,

  async run(demo) {
    const { page, fx, expect } = demo;
    const id = stamp();
    const history = echoMarker('kept-history', id);
    const retry = page.locator(`${ACTIVE}[data-testid="connect-retry"]`);
    const fault = { armed: false, injected: 0 };
    /** Types of every message the page sent, in order (the routed socket is observed here). */
    const sent: string[] = [];
    const sentCount = (type: string) => sent.filter((t) => t === type).length;

    demo.note(
      'Part 1\'s connect failure is INJECTED at the page\'s WebSocket (the restore\'s sm:connect is ' +
      'answered with sm:error and never reaches the backend). It demonstrates how the app treats a ' +
      'failed connect; it does not demonstrate a backend or daemon failing by itself.'
    );
    demo.note(
      'Not covered: a tab whose daemon was actually restarted (BEAGLE_E2E_DAEMON_RESTART kills the ' +
      'shared session daemon, which this tool will not do unasked) and an unreachable SSH host.'
    );

    // Must be in place before the first navigation: a socket opened earlier is not routed.
    // `/ws` is the app's backend socket (messages.ts getWebSocketUrl); Vite's HMR socket is not.
    await page.routeWebSocket(/\/ws(\?.*)?$/, (socket) => {
      const server = socket.connectToServer();
      socket.onMessage((message) => {
        if (typeof message === 'string') {
          try {
            const parsed = JSON.parse(message) as { type?: string; payload?: { correlationId?: string } };
            if (parsed.type) sent.push(parsed.type);
            if (fault.armed && parsed.type === 'sm:connect' && parsed.payload?.correlationId) {
              fault.injected++;
              const correlationId = parsed.payload.correlationId;
              socket.send(JSON.stringify({
                type: 'sm:error',
                payload: { correlationId, requestId: correlationId, error: FAULT },
              }));
              return; // never reaches the backend
            }
          } catch { /* not JSON — forward untouched */ }
        }
        server.send(message);
      });
    });

    let tabCount = 0;
    let tabName = '';
    await demo.step('Give a local tab some history', async () => {
      await demo.openLocal();
      await fx.runCommand(page, history.command);
      await expect(fx.executionOutput(page).filter({ hasText: history.marker })).not.toHaveCount(0);
      tabCount = await fx.tabs(page).count();
      tabName = ((await fx.activeTab(page).locator('.tab-name').textContent()) ?? '').trim();
      expect(tabName, 'could not read the tab\'s name').not.toBe('');
      await demo.caption(`"${tabName}" has run a command — it has history worth keeping.`);
      await demo.pause(1500);
    });

    await demo.step('Reload while the tab\'s connect is made to fail', async () => {
      fault.armed = true;
      await demo.caption('Reloading. This tab\'s reconnect will be refused (injected fault).');
      await demo.reloadForRestore();
      await expect(retry, 'no Retry affordance appeared for the failed connect').toBeVisible({ timeout: 45_000 });
      expect(fault.injected, 'the restore never sent sm:connect, so no failure was injected').toBeGreaterThan(0);
    }, { note: `Injected reply: sm:error "${FAULT}"` });

    await demo.step('The tab is kept, marked failed, and offers Retry', async () => {
      await expect(fx.tabs(page), 'the failed tab was removed').toHaveCount(tabCount);
      await expect(fx.activeTab(page).locator('.tab-name')).toHaveText(tabName);
      // CommandInput.svelte: the button's title is the failure message.
      await expect(retry).toHaveAttribute('title', new RegExp(FAULT));
      await expect(retry).toHaveText(/Retry connection/);
      // placeholder.ts: with no session the placeholder is the connection status text.
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', /Connection failed/);
      await expect(fx.textarea(page)).toBeDisabled();
      await demo.caption('Connect failed — the tab is still here, and it offers "Retry connection".');
      await demo.pause(2500);
    });

    await demo.step('Retry succeeds: the tab reconnects and its history is back', async () => {
      fault.armed = false;
      await retry.click();
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', IDLE, { timeout: 60_000 });
      await expect(retry).toHaveCount(0);
      await expect(
        blocks(page).filter({ hasText: history.marker }),
        'the tab reconnected but the history it was kept for did not come back'
      ).toHaveCount(1, { timeout: 30_000 });
      const again = echoMarker('after-retry', id);
      await fx.runCommand(page, again.command);
      await expect(fx.executionOutput(page).filter({ hasText: again.marker })).not.toHaveCount(0);
      await demo.caption('Retry reconnected the SAME tab: its earlier command is back, and it runs new ones.');
      await demo.pause(2000);
    }, { note: 'The fault is disarmed before the click, so this connect is the real backend.' });

    if (!fx.isWindows) {
      demo.skipStep(
        'A brand-new tab pointed at a WSL distro that does not exist is kept, with Retry',
        'needs a Windows host (WSL connect)'
      );
      return;
    }

    await demo.step('A brand-new tab pointed at a WSL distro that does not exist is kept, with Retry', async () => {
      const launcher = page.locator(`${ACTIVE}.autocomplete-input`);
      const before = await fx.tabs(page).count();
      await fx.clickNewDesktop(page);
      await expect(fx.tabs(page)).toHaveCount(before + 1, { timeout: 10_000 });
      await fx.tabs(page).nth(before).click();
      await expect(launcher).toBeVisible({ timeout: 10_000 });

      // App.svelte `handleRunCommand`: a `wsl://…` typed into the launcher is a connection.
      const uri = `wsl://beagle-demo-missing-${id}`;
      await launcher.fill(uri);
      await demo.caption(`Connecting a new tab to ${uri} — no such distro.`);
      const stubsBefore = sentCount('desktop:addProcess');
      await launcher.press('Enter');
      // The tab really was created (desktop-process-rows.ts `addProcess` sends this), read off the wire.
      await expect
        .poll(() => sentCount('desktop:addProcess'), { timeout: 15_000, message: 'no stub tab was created for the connection' })
        .toBeGreaterThan(stubsBefore);
      // process-state.svelte.ts `createAndConnectProcess`: when the stub's own sm:connect fails
      // the tab is kept, its status says why, and the failure is recorded with a retry.
      await expect(retry, 'the tab whose connect really failed offers no Retry').toBeVisible({ timeout: 200_000 });
      await expect(retry).toHaveAttribute('title', /beagle-demo-missing/);
      await expect(fx.textarea(page)).toHaveAttribute('placeholder', /Connection failed/);
      await expect(launcher, 'the tab was removed — the desktop is back to its empty launcher').toHaveCount(0);
      await expect(fx.tabs(page), 'the desktop itself must stay').toHaveCount(before + 1);
      // The failure toast sits over the bottom-right corner, where the Retry button is.
      await toasts(page).locator('.toast-close').first().click().catch(() => {});
      await demo.caption('That connect really failed (no such distro). The tab is kept, with "Retry connection".');
      await demo.pause(2500);
    }, { note: 'A real failure, no injection: the backend itself refuses the connect. A missing distro fails in under a second; the budget is WSL\'s 180s connect timeout.' });
  },
};
