/**
 * The agent detail view's per-desktop choices: whether its top carousel of notices is collapsed to a strip, and
 * which agent terminals the user put back to the standard (un-stretched) block size.
 *
 * Both are the user's arrangement of a desktop, so they live where the desktop's layout lives — the daemon that
 * owns the desktop — as one desktop attachment (kind `agent-detail`, one per desktop, a binding like the notice
 * column's), and survive a reload, a desktop switch and a second window. Never the DOM (`no-dom-state`).
 *
 * Absent means the defaults: carousel expanded, every agent terminal stretched to fill its pane.
 */
import { flushSync } from 'svelte';
import { send } from './messages';

export const AGENT_DETAIL_KIND = 'agent-detail';
export const agentDetailAttachmentId = (desktopId: string) => `agent-detail:${desktopId}`;
/** A desktop never holds more than this many un-stretched terminals; the oldest choice goes first. */
export const MAX_STANDARD = 64;

export interface AgentDetailPrefs {
  collapsed: boolean;
  /** Daemon process ids of agent terminals shown at the standard block size instead of stretched. */
  standard: string[];
}

const DEFAULTS: AgentDetailPrefs = { collapsed: false, standard: [] };

/** A recorded payload as prefs, or null when it is not one. */
export function parseAgentDetail(payload: unknown): AgentDetailPrefs | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  const standard = Array.isArray(p.standard)
    ? p.standard.filter((x): x is string => typeof x === 'string' && x.length > 0).slice(-MAX_STANDARD)
    : [];
  return { collapsed: p.collapsed === true, standard };
}

function createAgentDetailStore() {
  let byDesktop = $state<Record<string, AgentDetailPrefs>>({});

  function write(desktopId: string, next: AgentDetailPrefs) {
    const isDefault = !next.collapsed && next.standard.length === 0;
    const copy = { ...byDesktop };
    if (isDefault) delete copy[desktopId];
    else copy[desktopId] = next;
    byDesktop = copy;
    const id = agentDetailAttachmentId(desktopId);
    if (isDefault) send('desktop:forgetAttachment', { id });
    else send('desktop:recordAttachment', { desktopId, id, kind: AGENT_DETAIL_KIND, payload: { ...next, standard: [...next.standard] } });
    flushSync();
  }

  const prefsOf = (desktopId: string | null | undefined): AgentDetailPrefs =>
    (desktopId && byDesktop[desktopId]) || DEFAULTS;

  return {
    /** Whether a desktop's carousel is collapsed to its strip. */
    collapsed(desktopId: string | null | undefined): boolean {
      return prefsOf(desktopId).collapsed;
    },
    setCollapsed(desktopId: string, collapsed: boolean) {
      const prior = prefsOf(desktopId);
      if (prior.collapsed === collapsed) return;
      write(desktopId, { ...prior, collapsed });
    },
    /** Whether an agent terminal fills its pane (the default) rather than showing at the standard block size. */
    stretched(desktopId: string | null | undefined, daemonProcessId: string): boolean {
      return !prefsOf(desktopId).standard.includes(daemonProcessId);
    },
    setStretched(desktopId: string, daemonProcessId: string, stretched: boolean) {
      const prior = prefsOf(desktopId);
      const has = prior.standard.includes(daemonProcessId);
      if (has === !stretched) return;
      const standard = stretched
        ? prior.standard.filter((x) => x !== daemonProcessId)
        : [...prior.standard, daemonProcessId].slice(-MAX_STANDARD);
      write(desktopId, { ...prior, standard });
    },
    /** A desktop's recorded choices, from its restored attachments. Nothing is written back. */
    restore(desktopId: string, attachments: ReadonlyArray<{ kind: string; payload?: unknown }>) {
      const row = attachments.find((a) => a.kind === AGENT_DETAIL_KIND);
      const prefs = row ? parseAgentDetail(row.payload) : null;
      const copy = { ...byDesktop };
      if (prefs && (prefs.collapsed || prefs.standard.length > 0)) copy[desktopId] = prefs;
      else if (desktopId in copy) delete copy[desktopId];
      else return;
      byDesktop = copy;
      flushSync();
    },
    /** Test seam. */
    reset() {
      byDesktop = {};
    }
  };
}

export const agentDetail = createAgentDetailStore();
