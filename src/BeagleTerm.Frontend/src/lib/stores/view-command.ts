/**
 * `/view` asks the host for the file before it opens a viewer: a mistyped path is said in the console,
 * under the command that asked, and the console stays where it was. Only the host's own "File not found" says a
 * file is missing; every other answer (a folder, a pipe, a host that is down or slow) is the viewer's to show.
 */
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { viewerHostLabel } from './viewer-host-lookup';
import { resolveHostPath } from '$lib/utils/transfer-commands';

/** How long `/view` waits for the host before the viewer opens and does its own waiting. */
export const VIEW_LOOKUP_MS = 1_500;

const NOT_FOUND = /^file not found\.?$/i;

/** True when the host's reason only says the file is not there. */
export function saysNotFound(reason: string | undefined): boolean {
  return !reason || NOT_FOUND.test(reason.trim());
}

/** The line that says a file is not there: the host it was looked for on, and the whole path. */
export function notFoundLine(path: string, hostLabel: string): string {
  return `Not found on ${hostLabel}: ${path}`;
}

/** The not-found line for `path` as `sessionManagerId`'s host sees it, or null when a viewer should open. */
export async function missingFileLine(path: string, sessionManagerId: string | null | undefined): Promise<string | null> {
  const cwd = sessionManagerId ? sessionManagerStore.getCwd(sessionManagerId) : undefined;
  const outcome = await tryRequest<{ exists?: boolean }>(
    'view:open',
    { path, sessionId: sessionManagerId ?? undefined },
    { resultTypes: ['view:info'], errorTypes: [], timeoutMs: VIEW_LOOKUP_MS }
  );
  if (outcome.ok) return null;
  // The host's "not found" is `view:info {exists: false, error}`, which the request layer reads as a failure.
  const said = outcome.error.payload as { exists?: boolean; error?: string } | undefined;
  if (!said || typeof said !== 'object' || said.exists !== false || !said.error || !saysNotFound(said.error)) return null;
  return notFoundLine(resolveHostPath(path, cwd) ?? path, viewerHostLabel(sessionManagerId));
}
