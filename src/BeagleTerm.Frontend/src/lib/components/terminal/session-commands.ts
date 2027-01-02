/** What `/browser`, `/wsl`, `/workspace`, `/doctor`, `/view`, `/db` and the transfer commands do. Terminal.svelte says which is which. */
import { flushSync } from 'svelte';
import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
import { addToActiveConsole } from '$lib/stores/console-add';
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
import { promptPlace } from '$lib/stores/prompt-place';
import { missingFileLine } from '$lib/stores/view-command';
import { normalizeBrowserAddress } from '$lib/utils/browser-bridge-client';
import { resolveHostPath } from '$lib/utils/host-path';
import { parseSinglePathArgument } from '$lib/utils/path-arguments';
import { parseTransferCommand } from '$lib/utils/transfer-commands';
import { followTransfer, pickAndUpload } from './typed-transfers';

/** A slash command as typed: the whole line, the line trimmed, its first word, and the rest with its spaces run together. */
export interface SlashLine {
  command: string;
  trimmed: string;
  cmd: string;
  rest: string;
  target: ExecutionTarget | null;
}

/** `/wsl`, `/workspace`: adds the machine to the desktop's CLI and targets it. False when the CLI cannot (an older daemon). */
function addMachineToCli(command: string, other: { kind: 'wsl' | 'ssh'; uri: string; label: string; detail: string }): boolean {
  const added = addToActiveConsole(other);
  if (!added) return false;
  void added.then((r) => {
    if ('message' in r) desktopStore.addCommandError(command, r.message);
    else desktopStore.addCommandInfo(command, `Connecting to ${other.label} in the background. A command you run now waits for it.`);
  });
  return true;
}

export function openBrowser({ command, rest }: SlashLine): void {
  const desktopId = desktopStore.activeDesktopId;
  const url = normalizeBrowserAddress(rest);
  if (!desktopId || !url) {
    desktopStore.addCommandInfo(command, 'Usage: /browser <url>   e.g. /browser localhost:5173');
    return;
  }
  browserPanelStore.open(desktopId, url).then(
    (panel) => desktopStore.addCommandInfo(command, `Opened ${panel.url}`),
    (e) => desktopStore.addCommandError(command, e instanceof Error ? e.message : 'Could not open the page')
  );
}

export function connectWsl({ command, rest }: SlashLine): void {
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return;
  const distro = rest || undefined;
  const uri = distro ? `wsl://${distro}` : 'wsl://';
  // The same path the connection picker takes: a visible stub while the connect is out, a
  // toast and a retry when it fails, and a disconnect if the tab is gone by the time it
  // lands. The hand-rolled connect this replaced had none of the three — `/wsl NoSuchDistro`
  // cleared the input and did nothing.
  // One CLI per desktop (docs/features/cli.md): the machine joins the CLI and becomes its target. A daemon
  // without console ops gets it on a desktop of its own.
  if (addMachineToCli(command, { kind: 'wsl', uri, label: distro ?? 'WSL', detail: 'WSL' })) return;
  desktopStore.createAndConnectProcess(desktopId, 'wsl', uri, distro ?? 'WSL', { byUser: true });
}

export function connectWorkspace({ command, rest }: SlashLine): void {
  if (!rest) {
    desktopStore.addCommandInfo(command, 'Usage: /workspace user@host');
    return;
  }
  // /workspace user@host: create PowerShell session via workspace server
  const desktopId = desktopStore.activeDesktopId;
  if (!desktopId) return;
  // `workspace://`, not `ssh://`: only the workspace scheme has a session server behind it
  // (ssh:// is raw-PTY-only), so the ssh:// this used to send was refused by sm:connect
  // every time — and with no failure handler, silently. See the /wsl case above.
  // The address may be typed with its scheme.
  const address = rest.replace(/^(?:workspace|ssh):\/\//, '');
  if (addMachineToCli(command, { kind: 'ssh', uri: `workspace://${address}`, label: address, detail: 'SSH' })) return;
  desktopStore.createAndConnectProcess(desktopId, 'ssh', `workspace://${address}`, address, { byUser: true });
}

/** The host to run the checks on: the one named, else the one the prompt is on. */
export function doctorHostOf({ command, rest, target }: SlashLine): string | null {
  let doctorHost: string;
  if (!rest) {
    // Auto-detect the host the prompt is on
    const autoHost = promptPlace(target).host;
    if (!autoHost) {
      desktopStore.addCommandInfo(command, 'Usage: /doctor <host>\nExample: /doctor workspace://user@host or /doctor wsl://Ubuntu');
      return null;
    }
    doctorHost = autoHost;
  } else {
    // Add scheme if missing
    let host = rest;
    if (!host.includes('://')) {
      host = `workspace://${host}`;
    }
    doctorHost = host;
  }
  desktopStore.addCommandInfo(command, `Running diagnostics for ${doctorHost}...`);
  return doctorHost;
}

export function viewFile({ command, trimmed, cmd, target }: SlashLine, onViewRequest?: (filePath: string, ownerProcessId?: string) => void): void {
  // The text as typed, not `rest`: that is re-joined from a whitespace split.
  const arg = parseSinglePathArgument(trimmed.slice(cmd.length), 'Usage: /view <filepath>');
  if (!arg.ok) {
    desktopStore.addCommandInfo(command, arg.error);
    return;
  }
  // The console the command was typed in, held across the wait for the host's answer.
  const place = promptPlace(target);
  // Another machine's shell is no tab the viewer could ask for its folder later: the path is made whole now.
  const path = target?.shell ? resolveHostPath(arg.path, place.cwd) ?? arg.path : arg.path;
  void missingFileLine(arg.path, place.sessionManagerId).then((missing) => {
    if (missing) desktopStore.addCommandError(command, missing, target ?? undefined);
    else onViewRequest?.(path, place.ownerProcessId);
    flushSync();
  });
}

export function browseDatabase({ command, trimmed, cmd, target }: SlashLine,
  onDatabaseRequest?: (path: string, sessionManagerId: string | null, ownerProcessId: string | null) => void): void {
  const arg = parseSinglePathArgument(trimmed.slice(cmd.length), 'Usage: /db <path-to-sqlite-file>');
  if (!arg.ok) {
    desktopStore.addCommandInfo(command, arg.error);
    return;
  }
  // Routed to the foreground session — the one this prompt runs commands on — so a WSL/SSH
  // tab browses a database on ITS host. The path is made absolute here because db:connect
  // requires one (the file:* verbs behind /edit resolve on the daemon instead).
  const ctx = promptPlace(target);
  const path = resolveHostPath(arg.path, ctx.cwd);
  if (!path) {
    desktopStore.addCommandError(command, `Cannot resolve "${arg.path}": the session's working directory is not known yet. Use an absolute path.`);
    return;
  }
  onDatabaseRequest?.(path, ctx.sessionManagerId ?? null, ctx.process?.id ?? null);
}

/** False when the line is no transfer after all. */
export function transferFiles({ command, trimmed, cmd, rest, target }: SlashLine): boolean {
  // No path given: the native picker, uploading into the session's working directory.
  if ((cmd === '/upload' && !rest) || (cmd === '/sync' && /^up$/i.test(rest))) {
    void pickAndUpload(command, cmd === '/sync' ? 'folders' : 'files', target ?? undefined);
    return true;
  }
  // Captured at the keypress: the transfer finishes later, and its result belongs under the
  // command that started it, not in whichever tab is in front by then.
  const place = promptPlace(target);
  const result = parseTransferCommand(trimmed, place.sessionId ?? place.sessionManagerId, {
    sessionManagerId: place.sessionManagerId,
    cwd: place.cwd
  });
  if (!result) return false;
  if (!result.ok) {
    desktopStore.addCommandError(command, result.error, target ?? undefined);
    return true;
  }
  const { type: msgType, ...payload } = result.payload;
  const verb = cmd === '/download' ? 'Download' : cmd === '/upload' ? 'Upload' : 'Sync';
  desktopStore.addCommandInfo(command, `${verb}ing...`, target ?? undefined);
  followTransfer(command, verb, msgType, payload, target ?? undefined);
  return true;
}
