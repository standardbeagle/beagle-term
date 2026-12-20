/**
 * The status bar's left zone (core-state UI, Decision 6): the window's and the fleet of hosts' health, and only when
 * something is wrong. Nothing about the focused tile — its header says where it is.
 */
import type { HostActName, HostActButton } from './connection-summary';

export interface HealthHost {
  key: string;
  label: string;
  state: 'connected' | 'connecting' | 'reconnecting' | 'disconnected' | 'failed';
  idle?: boolean;
  /** Reconnecting, but long absent: said as such, and its act is to try now, not to stop. */
  away?: boolean;
  acts: HostActButton[];
}

export interface HealthItem {
  key: string;
  /** `⊘` down, `◌` coming back. */
  glyph: '⊘' | '◌';
  text: string;
  /** The one act offered beside it (Reconnect, Cancel), when the host offers one. */
  act: { act: HostActName; label: string; disabled?: boolean } | null;
}

/** What is wrong, worst first: one item per host; several hosts down fold into one (`⊘ 2 hosts down`) with a menu. */
export function healthItems(hosts: readonly HealthHost[]): { items: HealthItem[]; folded: HealthHost[] | null } {
  const wrong = hosts.filter((h) => !h.idle && h.state !== 'connected');
  const items = wrong.map((h): HealthItem => {
    const coming = h.state === 'reconnecting' || h.state === 'connecting';
    const preferred = coming && !h.away ? ['cancel'] : ['reconnect', 'reconnect-now', 'connect'];
    const act = h.acts.find((a) => preferred.includes(a.act)) ?? null;
    return {
      key: h.key,
      glyph: coming ? '◌' : '⊘',
      text: `${h.label} ${h.away ? 'away' : coming ? `${h.state}…` : 'disconnected'}`,
      act: act ? { act: act.act, label: act.label, disabled: act.disabled } : null
    };
  });
  const down = wrong.filter((h) => h.state === 'disconnected' || h.state === 'failed');
  if (down.length > 1) {
    const rest = items.filter((i) => i.glyph === '◌');
    return {
      items: [{ key: '*', glyph: '⊘', text: `${down.length} hosts down`, act: null }, ...rest],
      folded: down
    };
  }
  return { items, folded: null };
}
