/**
 * What a host needs before a connect can work, read off a failed `sm:connect` (the backend composes
 * it: HostSetupProblem.ForClient). One reader, so a tab's status, its card and its retry agree.
 */
import type { HostSetup } from '$lib/stores/connection.svelte';
import { isFirstInstall, TEXT } from './first-install-text';

export function setupOf(error: unknown): HostSetup | undefined {
  const setup = (error as { payload?: { setup?: HostSetup | null } } | null)?.payload?.setup;
  return setup && typeof setup.reason === 'string' ? setup : undefined;
}

/** A tab's status line for a connect that failed. */
export function connectFailedStatus(error: Error): string {
  const setup = setupOf(error);
  if (isFirstInstall(setup)) return `Not connected: ${TEXT.phrase}`;
  return setup ? `Setup needed: ${setup.reason}` : `Connection failed: ${error.message}`;
}
