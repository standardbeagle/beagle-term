// e2e: windows: branches on win32
/**
 * The phone's cards tell agents apart at a glance (docs/design/web-client/DESIGN.md, "Mobile UI › Cards"), against the
 * real backend: four agent terminals are started in three git repositories — Claude in `alpha`, Antigravity in
 * `beta`, and two Claudes in `gamma` — and each card on the phone's Terminals tab must lead with its project and the
 * branch the daemon read, name its agent, and the two `gamma` Claudes must each carry a disambiguator that differs.
 *
 * The agents are copies of this test's own node executable named after the CLIs (`claude`, `agy`), running an idle
 * script: the daemon's AgentProcessDetector names an agent by its executable — on Windows the process table carries no
 * arguments, so a `node claude.js` would not do — and no real agent runs. They are spawned through the window's bus with
 * a `cwd` (no desktop row: the phone lists every live terminal, placed or not).
 *
 * `mobile-card-identity-fixture.spec.ts` covers every card kind on a fixed picture (and takes the screenshots).
 */

import { test, expect, devices, type Browser, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import { closeAllSessions, waitForSession } from '../fixtures';
import { e2eTmpdir } from '../fixtures/temp';

const iphone: Record<string, unknown> = { ...devices['iPhone 13'] };
delete iphone.defaultBrowserType;

async function openPhone(browser: Browser, baseURL: string | undefined): Promise<Page> {
  const context = await browser.newContext({ ...iphone, baseURL });
  const phone = await context.newPage();
  await phone.goto('/m/');
  await expect(phone.getByTestId('mobile-app')).toBeVisible({ timeout: 30_000 });
  await expect(phone.getByTestId('mobile-link')).toHaveAttribute('data-link', 'connected', { timeout: 30_000 });
  return phone;
}

/** A git repository on branch `branch`, with one commit and an idle script for a fake agent to run. */
function repo(parent: string, name: string, branch: string): string {
  const dir = join(parent, name);
  mkdirSync(dir, { recursive: true });
  execFileSync('git', ['init', '-q', '-b', branch, dir]);
  execFileSync('git', ['-C', dir, '-c', 'user.email=e2e@example.invalid', '-c', 'user.name=e2e', 'commit', '-q', '--allow-empty', '-m', 'init']);
  writeFileSync(join(dir, 'agent.js'), `process.stdout.write('ready in ${name}\\r\\n> '); setInterval(() => {}, 1 << 30);\n`);
  return dir;
}

/** A copy of this node executable named after an agent CLI, so the daemon sees that agent running. */
function fakeAgent(bin: string, agent: string): string {
  const path = join(bin, process.platform === 'win32' ? `${agent}.exe` : agent);
  copyFileSync(process.execPath, path);
  return path;
}

/** Starts `<exe> agent.js` in `dir` through the window's bus, with no desktop row. Returns its process id. */
async function spawnAgent(page: Page, dir: string, exe: string): Promise<string> {
  return page.evaluate(async ({ dir, exe, script }) => {
    const ds = (await import('/src/lib/stores/desktop.svelte.ts' as string)) as {
      desktopStore: { activeDesktop: { processes: Array<{ sessionManagerId?: string }> } | null };
    };
    const msgs = (await import('/src/lib/stores/messages.ts' as string)) as {
      send: (t: string, p: unknown) => void;
      on: (t: string, h: (p: Record<string, unknown>) => void) => () => void;
    };
    const sm = ds.desktopStore.activeDesktop?.processes.find((p) => p.sessionManagerId)?.sessionManagerId;
    if (!sm) throw new Error('no session manager on the active desktop');
    const correlationId = crypto.randomUUID();
    return await new Promise<string>((resolve, reject) => {
      const timer = setTimeout(() => { off(); reject(new Error('process:spawned never came')); }, 30_000);
      const off = msgs.on('process:spawned', (p) => {
        if (p.correlationId !== correlationId) return;
        clearTimeout(timer); off();
        resolve(String(p.processId ?? p.sessionId));
      });
      msgs.send('process:spawn', {
        sessionManagerId: sm, command: exe, args: [script], cwd: dir, cols: 100, rows: 30, correlationId, usePty: true
      });
    });
  }, { dir, exe, script: join(dir, 'agent.js') });
}

test.describe('mobile card identity', () => {
  test.setTimeout(240_000);

  test('four agents in three projects: each card leads with its project and agent, and the twins are told apart', async ({ page, browser, baseURL }, testInfo) => {
    const token = randomUUID().slice(0, 6);
    const parent = mkdtempSync(join(e2eTmpdir(), `beagle-cards-${token}-`));
    const alpha = `alpha-${token}`;
    const beta = `beta-${token}`;
    const gamma = `gamma-${token}`;
    const dirs = {
      alpha: repo(parent, alpha, 'main'),
      beta: repo(parent, beta, 'feat/login'),
      gamma: repo(parent, gamma, 'main')
    };
    const bin = join(parent, 'bin');
    mkdirSync(bin);
    const claude = fakeAgent(bin, 'claude');
    const agy = fakeAgent(bin, 'agy');

    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
    const phone = await openPhone(browser, baseURL);
    try {
      const ids = {
        alpha: await spawnAgent(page, dirs.alpha, claude),
        beta: await spawnAgent(page, dirs.beta, agy),
        gamma1: await spawnAgent(page, dirs.gamma, claude),
        gamma2: await spawnAgent(page, dirs.gamma, claude)
      };
      await phone.getByTestId('mobile-tab-terminals').tap();
      const card = (id: string) => phone.locator(`[data-testid="mobile-terminal-card"][data-process-id="${id}"]`);
      const project = (id: string) => card(id).getByTestId('mobile-card-project');
      const agent = (id: string) => card(id).getByTestId('mobile-card-agent');

      // The daemon finds the agent on its next activity tick; the listing names the project. Ask again until both
      // are on every card (a push alone also triggers a re-listing, so this is belt and braces).
      await expect.poll(async () => {
        await phone.getByTestId('mobile-refresh').tap();
        const agents = await Promise.all(Object.values(ids).map((id) => agent(id).textContent().catch(() => null)));
        return agents;
      }, { timeout: 60_000, intervals: [2_000], message: 'the cards never named their agents' })
        .toEqual(['Claude Code', 'Antigravity', 'Claude Code', 'Claude Code']);

      await expect(project(ids.alpha)).toHaveText(alpha);
      await expect(project(ids.beta)).toHaveText(beta);
      await expect(project(ids.gamma1)).toHaveText(gamma);
      await expect(project(ids.gamma2)).toHaveText(gamma);
      await expect(card(ids.alpha).getByTestId('mobile-card-branch')).toHaveText('main');
      await expect(card(ids.beta).getByTestId('mobile-card-branch')).toHaveText('feat/login');

      // Different projects need nothing more; the two gamma Claudes each get one fact, and it differs.
      await expect(card(ids.alpha).getByTestId('mobile-card-tell')).toHaveCount(0);
      await expect(card(ids.beta).getByTestId('mobile-card-tell')).toHaveCount(0);
      const tell1 = await card(ids.gamma1).getByTestId('mobile-card-tell').innerText();
      const tell2 = await card(ids.gamma2).getByTestId('mobile-card-tell').innerText();
      expect(tell1).not.toBe(tell2);

      // Each card's headline is the terminal's one name (docs/design/terminal-names.md): an agent with no title of its
      // own is "<agent> · <project>".
      await expect(card(ids.alpha).getByTestId('mobile-card-name')).toHaveText(`Claude Code · ${alpha}`);
      await expect(card(ids.beta).getByTestId('mobile-card-name')).toHaveText(`Antigravity · ${beta}`);

      // Accessible names read "name, project, agent, state" and no two of the four are the same.
      await expect(card(ids.alpha)).toHaveAttribute('aria-label', new RegExp(`^Claude Code · ${alpha}, ${alpha} on main, Claude Code, `));
      await expect(card(ids.beta)).toHaveAttribute('aria-label', new RegExp(`^Antigravity · ${beta}, ${beta} on feat/login, Antigravity, `));
      const names = await Promise.all(Object.values(ids).map((id) => card(id).getAttribute('aria-label')));
      expect(new Set(names).size).toBe(4);

      await phone.screenshot({ path: testInfo.outputPath('mobile-card-identity-live.png'), fullPage: true });
    } catch (error) {
      console.log(`[mobile card identity] phone:\n${(await phone.locator('main').innerText().catch(() => '')).slice(-2000)}`);
      throw error;
    } finally {
      await phone.context().close();
      await closeAllSessions();
    }
  });
});
