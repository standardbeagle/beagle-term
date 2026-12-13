/**
 * `/acp` as typed in the terminal input (D10, docs/design/agent-chat-improvements.md).
 *
 *  - bare `/acp` asks the session's host what to do (`acp:agents`): start `BEAGLE_ACP_COMMAND`, or open the picker
 *    with the project's last agent preselected;
 *  - `/acp <name>` skips the picker: the host resolves the name through its agent registry, and an unknown name runs
 *    that CLI, as it always has;
 *  - `/acp <cli> args…` passes the arguments through verbatim.
 *
 * Pure: no store, no component. Which agent a project means is the host's decision; this only reads the line.
 */
import { parseCommandLine } from './command-line';

export type AcpCommand =
  | { kind: 'bare' }
  /** `command` is the whole spec after `/acp` (the host splits it); `args` its words after the first. */
  | { kind: 'named'; command: string; args: string[]; label: string };

/** Reads `/acp …`, or null for any other line. */
export function parseAcpCommand(input: string): AcpCommand | null {
  const trimmed = input.trim();
  if (trimmed !== '/acp' && !/^\/acp\s/.test(trimmed)) return null;
  const spec = trimmed.slice(4).trim();
  if (!spec) return { kind: 'bare' };
  const parts = parseCommandLine(spec);
  if (parts.length === 0 || !parts[0]) return { kind: 'bare' };
  return { kind: 'named', command: spec, args: parts.slice(1), label: `ACP: ${parts[0]}` };
}

/** One agent the picker offers, as the host listed it. */
export interface AcpAgentOption {
  id: string;
  displayName: string;
  installHint?: string | null;
}

/** The host's answer to `acp:agents` (AcpAgentChoice.Menu on the daemon). */
export interface AcpAgentMenu {
  agents: AcpAgentOption[];
  lastAgentId?: string | null;
  preselect?: string | null;
  useEnvCommand: boolean;
}

/** Reads an `acp:agents` reply defensively: a missing or malformed field is "none". */
export function readAcpAgentMenu(payload: unknown): AcpAgentMenu {
  const p = (payload ?? {}) as Record<string, unknown>;
  const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
  const agents = Array.isArray(p.agents)
    ? p.agents.flatMap((a): AcpAgentOption[] => {
        const r = (a ?? {}) as Record<string, unknown>;
        const id = str(r.id);
        return id ? [{ id, displayName: str(r.displayName) ?? id, installHint: str(r.installHint) }] : [];
      })
    : [];
  return { agents, lastAgentId: str(p.lastAgentId), preselect: str(p.preselect), useEnvCommand: p.useEnvCommand === true };
}

/**
 * The agents whose id or display name contains every word of `query` (case-insensitive), in the host's order. An
 * empty query keeps them all.
 */
export function filterAcpAgents(agents: readonly AcpAgentOption[], query: string): AcpAgentOption[] {
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length === 0) return [...agents];
  return agents.filter((a) => {
    const hay = `${a.id} ${a.displayName}`.toLowerCase();
    return words.every((w) => hay.includes(w));
  });
}
