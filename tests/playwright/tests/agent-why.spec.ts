// e2e: windows: not yet tried on Linux
import { mkdirSync, writeFileSync, chmodSync } from 'node:fs';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';
import type { Page } from '@playwright/test';
import { test, expect } from '../fixtures/shared';
import { resetAppState, runCommand, closeDockedProcesses, isWindows } from '../fixtures/index';
import { e2eTmpdir } from '../fixtures/temp';

/**
 * "Is it stuck, and on what?" end to end: a fake agent (a real program named `claude` drawing Claude Code's chrome,
 * its turn over with a subagent still running) plus a fake fleet run queued for it. The run reaches the daemon the
 * way every run does — the window's fleet relay hands the terminal's daemon the runs that terminal started
 * (`process:report-waits`) — and the daemon decides the line (ActivityWhy), pushes it with the activity, and the
 * window shows it: in the docked card's brief hover, its visible age, and the Fleet panel's Agents list.
 *
 * The run is injected into the window's allocation snapshot rather than queued on a real machine: on a Windows box
 * the daemon cannot trace a run's process back to its terminal (provenance reads /proc), and the join from run to
 * terminal is the relay's unit tests' (fleet-waits-relay.test.ts). Everything after the snapshot is real.
 */
test.describe.configure({ mode: 'serial' });

const ACTIVE = '.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block';

test.beforeEach(async ({ localPage }) => {
  await resetAppState(localPage);
  await closeDockedProcesses(localPage);
});

test.afterEach(async ({ localPage }) => {
  await localPage.evaluate(() => (window as unknown as { __stopFleetE2E?: () => void }).__stopFleetE2E?.());
  await closeDockedProcesses(localPage);
  // The fake agent sleeps for ten minutes: end it, or a later spec counts it as an agent (an agent slot, a dock card).
  await resetAppState(localPage);
});

/** Claude Code's chrome between turns with one background agent: working, in background, until killed. */
function fakeScript(): string {
  return [
    '[Console]::OutputEncoding = [Text.Encoding]::UTF8',
    '$e = [char]27',
    '$rule = ([string][char]0x2500) * 40',
    '$agentRow = "  " + [char]0x25EF + " general-purpose  Run the suites"',
    'function Frame([string[]]$lines) { [Console]::Out.Write("$e[2J$e[H" + ($lines -join "`r`n") + "`r`n"); [Console]::Out.Flush() }',
    "$waiting = @('* Started a subagent on the suites; I will pick up its results.', '', $rule, '>', $rule, '  bypass permissions on - 1 background task - /tasks to see subagents', '', '  main', $agentRow)",
    'Frame $waiting',
    'Start-Sleep -Seconds 600'
  ].join('\n');
}

function makeFake(base: string): string {
  mkdirSync(base, { recursive: true });
  writeFileSync(join(base, 'fake-claude.ps1'), fakeScript(), 'utf8');
  if (isWindows) {
    const exe = join(base, 'claude.cmd');
    writeFileSync(exe, `@echo off\r\npwsh -NoLogo -NoProfile -File "%~dp0fake-claude.ps1"\r\n`);
    return exe;
  }
  const exe = join(base, 'claude');
  writeFileSync(exe, `#!/bin/sh\nexec pwsh -NoLogo -NoProfile -File "$(dirname "$0")/fake-claude.ps1"\n`);
  chmodSync(exe, 0o755);
  return exe;
}

/** What these tests read of the page's process-activity store (imported inside the page, so tsc cannot see it). */
type ProcessActivityModule = {
  processActivity: {
    all(): [string, { agent?: string; why?: { detail?: string } }][];
    get(id: string): { why?: { detail?: string } } | undefined;
  };
};

/** The daemon process id of the terminal running the fake, once the daemon has described it with a why-line. */
async function fakeAgentId(page: Page): Promise<string> {
  let id: string | null = null;
  await expect.poll(async () => {
    id = await page.evaluate(async () => {
      const { processActivity } = (await import('/src/lib/stores/process-activity.svelte.ts' as string)) as ProcessActivityModule;
      return processActivity.all().find(([, a]) => a.agent === 'claude' && a.why)?.[0] ?? null;
    });
    return id;
  }, { message: 'the daemon never described the fake agent with a why-line', timeout: 60_000 }).not.toBeNull();
  return id!;
}

/** A fleet run queued on a full machine for that terminal, in the window's allocation snapshot, kept fed. */
async function queueFakeRun(page: Page, processId: string): Promise<void> {
  await page.evaluate(async (pid) => {
    const { fleetAllocationStore } = (await import('/src/lib/stores/fleet-allocation.svelte.ts' as string)) as {
      fleetAllocationStore: {
        start(): () => void;
        refresh(): Promise<void>;
        snapshot: { rev?: number; instanceId?: string } | null;
        apply(snapshot: never): void;
      };
    };
    (window as unknown as { __stopFleetE2E?: () => void }).__stopFleetE2E = fleetAllocationStore.start();
    await fleetAllocationStore.refresh();
    const held = fleetAllocationStore.snapshot;
    fleetAllocationStore.apply({
      rev: (held?.rev ?? 0) + 1_000_000_000,
      instanceId: held?.instanceId ?? 'e2e-why',
      machines: [], hosts: [], agents: [],
      allocations: [{
        id: 'r-why-e2e', machine: 'build-a', kind: 'test', state: 'waiting', name: 'tman gate', group: 'test',
        position: 4, waitReason: 'memory full', origin: { method: 'label', processId: pid },
        // Its history says it starts in about a quarter of an hour (the daemon's FleetEstimates, injected here).
        estimatedStartAt: Date.now() + 15 * 60_000 + 30_000, predictedWallSeconds: 660, predictedRuns: 32
      }]
    } as never);
  }, processId);
}

test('a working agent waiting on a queued fleet run says so, in the hover and the Agents list', async ({ localPage: page }) => {
  test.setTimeout(180_000);
  const exe = makeFake(join(e2eTmpdir(), `beagle-why-${randomUUID().slice(0, 8)}`));
  // Forward slashes: a command line is read bash-style, and a backslash there is an escape.
  await runCommand(page, `/x ${exe.replace(/\\/g, '/')}`);

  const pid = await fakeAgentId(page);
  await queueFakeRun(page, pid);

  const expected = 'waiting on 1 fleet run queued on build-a (memory full, #4 in line)';
  // The daemon decided it from the reported run and its own reading of the screen.
  await expect.poll(async () => page.evaluate(async (id) => {
    const { processActivity } = (await import('/src/lib/stores/process-activity.svelte.ts' as string)) as ProcessActivityModule;
    return processActivity.get(id)?.why?.detail ?? '';
  }, pid), { message: 'the daemon never named the queued run in its why-line', timeout: 30_000 }).toContain(expected);

  // Docked, its card answers at a glance: the brief hover is the why-line, before the details.
  const block = page.locator(ACTIVE).filter({ has: page.locator('[data-testid="pane-dock"]') }).last();
  await expect(block.locator('[data-testid="pane-dock"]')).toBeVisible({ timeout: 30_000 });
  await block.locator('[data-testid="pane-dock"]').click();
  const card = page.locator('aside.dock-sidebar .dock-card[data-agent="claude"]');
  await expect(card).toBeVisible({ timeout: 20_000 });
  // What it is doing, and for how long, is on the card without a hover.
  await expect(card.getByTestId('dock-state')).toContainText(/working|quiet/, { timeout: 15_000 });
  await card.hover();
  await page.mouse.move(5, 5);
  await card.hover({ position: { x: 30, y: 12 } });
  const why = page.getByTestId('dock-hover-why');
  await expect(why).toBeVisible({ timeout: 2_000 });
  await expect(why).toContainText(`Working · ${expected}`);
  await expect(why).toContainText(/next run starts in ~1\dm/);
  await expect(why).toHaveAttribute('data-level', 'waiting');

  // The Agents list in the Fleet panel: the same words, and the run with its place in line.
  await page.mouse.move(5, 5);
  await page.evaluate(async () => {
    const { fleetPanel } = (await import('/src/lib/stores/fleet-allocation.svelte.ts' as string)) as { fleetPanel: { open(): void } };
    fleetPanel.open();
  });
  const agentRow = page.locator(`[data-testid="agent-row"][data-process-id="${pid}"]`);
  await expect(agentRow).toBeVisible({ timeout: 10_000 });
  await expect(agentRow.getByTestId('agent-row-why')).toContainText(expected);
  await expect(agentRow.getByTestId('agent-row-run')).toContainText('tman gate — queued on build-a · #4 in line · memory full · starts in ~1');
  // The estimate the daemon put in the line, as its own column.
  await expect(agentRow.getByTestId('agent-row-estimate')).toContainText(/next run starts in ~1\dm/);
  await page.getByRole('button', { name: 'Close fleet panel' }).click();
});
