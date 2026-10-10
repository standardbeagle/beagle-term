import type { Locator, Page } from '@playwright/test';
import { ACTIVE, textarea } from '../lib/fixtures';

/** A short token unique to this run, so a marker can never match a previous run's leftovers. */
export function stamp(): string {
  return `${Date.now().toString(36)}${Math.random().toString(36).slice(2, 5)}`;
}

/**
 * A PowerShell command that prints `<prefix>-<id>` without that exact text appearing in the
 * command line itself. The execution block's header shows the command as typed, so a marker
 * written literally would be "found" in any tab the command was merely SENT to; this way a match
 * on the marker is a match on output.
 */
export function echoMarker(prefix: string, id: string): { command: string; marker: string } {
  return { command: `Write-Output ('${prefix}-' + '${id}')`, marker: `${prefix}-${id}` };
}

/** Types a command and presses Enter — and does NOT wait for it (unlike the fixture `runCommand`). */
export async function submit(page: Page, command: string): Promise<void> {
  const ta = textarea(page);
  await ta.fill(command);
  await ta.press('Enter');
}

/** Execution blocks on the active desktop (`ExecutionBlock.svelte` → `.execution-block`). */
export const blocks = (page: Page): Locator => page.locator(`${ACTIVE}.execution-block`);

/** The active desktop's root (`.desktop-content:not(.hidden)`, the fixtures' scope). */
export const activeDesktop = (page: Page): Locator => page.locator(ACTIVE.trim());

/** Every mounted desktop, hidden ones included — desktops are CSS-hidden, not unmounted. */
export const allDesktops = (page: Page): Locator => page.locator('.desktop-content');

/** Toasts (`NotificationToast.svelte` → `.toast-container .toast`). */
export const toasts = (page: Page): Locator => page.locator('.toast-container .toast');

/** `placeholder.ts`: "Enter command..." idle, "Running..." while a command executes. */
export const IDLE = /Enter command/;
export const RUNNING = /Running/;
