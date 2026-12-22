/**
 * No browser test starts a real agent CLI (AgentStandIns; .claude/rules/e2e-test-requirements.md). The
 * daemon takes the login shell's PATH, which puts an installed CLI ahead of the stand-ins, so this checks
 * what a started daemon really resolves: a backlog task gets the stand-in, and an agent with none is
 * refused in words. The rule itself is unit tested (AgentStandInsTests).
 */
import { test, expect, type Page } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { closeAllSessions, executionOutput, runCommand, waitForSession } from '../fixtures';
import { EXPECTED_REFUSAL, agentRefusalsLog } from '../fixtures/agent-refusals-reporter';
import { e2eTmpdir } from '../fixtures/temp';

const AGENT_SHIMS = process.env.BEAGLE_E2E_AGENT_SHIMS;

type Item = { id: string; state: string; reason?: string };

async function backlog(page: Page, method: string, payload: Record<string, unknown> = {}): Promise<{ ok: boolean; value?: unknown }> {
  return page.evaluate(async ({ method, payload }) => {
    const rpc = (await import('/src/lib/stores/rpc.ts' as string)) as {
      tryRequest(m: string, p: Record<string, unknown>, o?: { timeoutMs?: number }): Promise<{ ok: boolean; value?: unknown }>;
    };
    const r = await rpc.tryRequest(method, payload, { timeoutMs: 30_000 });
    return { ok: r.ok, value: r.ok ? r.value : undefined };
  }, { method, payload });
}

const refusals = () => {
  const log = agentRefusalsLog(process.env.BEAGLE_E2E_INSTANCE || 'e2e');
  return existsSync(log) ? readFileSync(log, 'utf8') : '';
};

test.describe('agent CLIs in a browser test', () => {
  test.skip(!AGENT_SHIMS, 'agent shims not on the backend PATH (set BEAGLE_E2E_AGENT_SHIMS)');
  test.setTimeout(120_000);

  test.beforeEach(async ({ page }) => {
    await closeAllSessions();
    await waitForSession(page, '/?auto-session');
  });
  test.afterEach(async () => { await closeAllSessions(); });

  test('a backlog task named for an agent starts the stand-in', async ({ page }) => {
    await runCommand(page, '(Get-Command agy).Source');
    await expect(executionOutput(page).last()).toContainText('agent-shims', { timeout: 30_000 });

    const before = refusals();
    const repo = mkdtempSync(join(e2eTmpdir(), 'beagle-agent-guard-'));
    execFileSync('git', ['init', '-q', repo]);
    const added = await backlog(page, 'backlog:add', { cwd: repo, agent: 'agy', prompt: 'agent guard', title: 'agent guard' });
    expect(added.ok, 'the backlog did not take the task').toBe(true);
    const { id } = (added.value as { item: Item }).item;
    try {
      const item = async () => ((await backlog(page, 'backlog:list')).value as { items: Item[] }).items.find((i) => i.id === id);
      // Refused, it would be `failed` with the guard's words. Started, it came from a stand-in directory.
      await expect.poll(async () => { const i = await item(); return `${i?.state} ${i?.reason ?? ''}`.trim(); }, { timeout: 60_000 })
        .toMatch(/^(running|done)/);
      expect(refusals(), 'the stand-in was refused').toBe(before);
    } finally {
      await backlog(page, 'backlog:remove', { id });
    }
  });

  test('an agent with no stand-in is refused, and the refusal is recorded', async ({ page }) => {
    test.info().annotations.push({ type: EXPECTED_REFUSAL, description: 'codex' });
    const before = refusals().length;
    await runCommand(page, '/x codex');
    await expect(page.locator('.desktop-content:not(.hidden)')).toContainText("'codex' has no stand-in here", { timeout: 30_000 });
    expect(refusals().slice(before)).toContain('\tcodex\t');
  });
});
