/**
 * The smart cd's jump to ANOTHER host (docs/features/smart-cd.md, "Other hosts"). The daemon decided the place —
 * `cd agnt` typed on one host names a checkout on another — and its shell function said so with a
 * `BeagleTerm.SmartCdJump` row. A runspace cannot move its console; only the window can, so this carries the decided
 * fact from the row (execution-output.ts) to the console entry that owns the process (CommandInput), which retargets the
 * console to that host — adding and connecting it when it is not one of the console's machines — and runs the cd
 * there. Nothing here decides anything.
 */
import type { ConnectionKind } from '$lib/types/session-models';
import type { DesktopProcess } from '$lib/types/desktop';
import type { ConsoleMachine } from '$lib/utils/console-target';
import type { ConsoleRefusal, OtherMachine } from './console.svelte';
import type { ObjectData } from '$lib/types/terminal';
import { connectionKindFromString } from '$lib/utils/connection';

/** The row type the shell function writes (SmartCdFunctions.ps1, Enter-BeagleSmartCdTarget). */
export const SMART_CD_JUMP_TYPE = 'BeagleTerm.SmartCdJump';

export interface SmartCdJump {
  /** The window's connection key for the host: what the console targets. */
  hostKey: string;
  kind: ConnectionKind;
  uri: string;
  label: string;
  path: string;
  /** What the user is shown: `host:path`. */
  display: string;
}

type Listener = (processId: string, jump: SmartCdJump) => void;
const listeners = new Set<Listener>();

/** The jump a row carries, or null when it is not a well-formed jump row. */
export function jumpOf(data: ObjectData | undefined): SmartCdJump | null {
  if (!data || data.typeName !== SMART_CD_JUMP_TYPE) return null;
  const p = data.properties ?? {};
  const str = (k: string) => (typeof p[k] === 'string' && (p[k] as string).length > 0 ? (p[k] as string) : null);
  const hostKey = str('Host');
  const path = str('Path');
  const kind = str('HostKind');
  if (!hostKey || !path || !kind) return null;
  const label = str('HostLabel') ?? hostKey;
  return {
    hostKey,
    kind: connectionKindFromString(kind),
    uri: str('HostUri') ?? '',
    label,
    path,
    display: str('Label') ?? `${label}:${path}`
  };
}

/**
 * Hands a jump row to the console that owns `processId`. True when the row was a jump (the caller then shows the
 * one-line note instead of the row).
 */
export function requestSmartCdJump(processId: string, data: ObjectData): boolean {
  const jump = jumpOf(data);
  if (!jump) return false;
  for (const fn of [...listeners]) fn(processId, jump);
  return true;
}

/** Called for every jump; the console entry acts on the ones for its own processes. */
export function onSmartCdJump(fn: Listener): () => void {
  listeners.add(fn);
  return () => listeners.delete(fn);
}

/**
 * The cd line the console runs on the target host. A lone cd runs as PowerShell in both shell modes (ps-bash does not
 * transpile it), so a path that needs quoting is a PowerShell single-quoted literal.
 */
export function cdLineFor(path: string): string {
  return /^[\w./~:@%+,-]+$/.test(path) ? `cd ${path}` : `cd '${path.replace(/'/g, "''")}'`;
}

/** What retargeting needs of the console store and the saved connections (the stores, or a test's fakes). */
export interface RetargetDeps {
  machinesOf(cli: DesktopProcess): ConsoleMachine[];
  setTarget(cli: DesktopProcess, hostKey: string, shell: null): Promise<ConsoleRefusal | null>;
  addMachine(cli: DesktopProcess, other: OtherMachine): Promise<{ hostKey: string } | ConsoleRefusal>;
  profileIdFor(hostKey: string): string | undefined;
}

/**
 * Points `cli`'s console at the jump's host: targets it when it is already one of the console's machines, else adds it
 * (through its saved connection when there is one), which targets it and connects it in the background. Answers the
 * machine the cd runs on, or the console's refusal.
 */
export async function retargetForJump(cli: DesktopProcess, jump: SmartCdJump, deps: RetargetDeps):
  Promise<{ machine: ConsoleMachine } | ConsoleRefusal> {
  const existing = deps.machinesOf(cli).find((m) => m.hostKey === jump.hostKey);
  if (existing) {
    const refused = await deps.setTarget(cli, existing.hostKey, null);
    return refused ?? { machine: existing };
  }
  const profileId = deps.profileIdFor(jump.hostKey);
  const added = await deps.addMachine(cli, {
    kind: jump.kind, uri: jump.uri, label: jump.label, detail: jump.display, hostKey: jump.hostKey,
    ...(profileId ? { profileId } : {})
  });
  if ('message' in added) return added;
  const machine = deps.machinesOf(cli).find((m) => m.hostKey === added.hostKey);
  return machine ? { machine } : { message: `${jump.label} could not be added to this console.` };
}

/** Test seam. */
export function resetSmartCdJumpsForTest(): void {
  listeners.clear();
}
