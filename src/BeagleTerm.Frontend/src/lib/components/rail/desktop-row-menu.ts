import { desktopStore } from '$lib/stores/desktop.svelte';
import { messagesMenuItem, terminalIdsOf } from '$lib/stores/terminal-marks';
import { railGraph } from '$lib/stores/rail.svelte';
import type { ContextMenuItem } from '../ContextMenu.svelte';
import { desktopLayouts } from '$lib/stores/desktop-layouts.svelte';
import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
import { buildDesktopMenu } from '$lib/utils/desktop-menu';
import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
import { sameComputer } from '$lib/utils/host-name';
import { countsForHome, homeKeyOfSource } from '$lib/utils/desktop-home';
import { desktopHomeHostKey } from '$lib/stores/desktop-home';
import type { Desktop } from '$lib/types/desktop';
import { hostLabelOf, performHostAct } from '$lib/utils/connection-summary';

/** The machines a desktop's terminals run on, each once, as `Home machine:` choices (Decision 3). */
function homeChoicesOf(desktop: Desktop): { key: string; label: string; current: boolean }[] {
  const homeKey = desktopHomeHostKey(desktop);
  const out: { key: string; label: string; current: boolean; conn: string }[] = [];
  for (const p of desktop.processes) {
    if (!countsForHome(p)) continue;
    const conn = processConnectionKey(p);
    if (out.some((c) => sameComputer(c.conn, conn))) continue;
    out.push({ key: homeKeyOfSource(p.source), label: hostLabelOf(conn), current: !!homeKey && sameComputer(homeKey, conn), conn });
  }
  return out.map(({ conn: _conn, ...c }) => c);
}

/** What the menu of a desktop's row offers, asked when it opens; null when there is no menu. */
export function desktopRowMenu(
  desktopId: string, acts: { rename: (id: string) => void; newProcess?: () => void }
): ContextMenuItem[] | null {
  const { newProcess } = acts;
  const desktop = desktopStore.desktops.find(d => d.id === desktopId);
  if (!desktop) return null;

  const items = buildDesktopMenu(
    {
      desktops: desktopStore.desktops.map((d) => ({ id: d.id, name: d.name, processCount: d.processes.length })),
      desktopId,
      hosts: railGraph().hostsOf(desktopId).map((h) => ({
        key: h.key,
        label: hostLabelOf(h.key, h.label),
        state: connectionStore.getConnectionState(h.key)?.state
      })),
      homeChoices: homeChoicesOf(desktop)
    },
    {
      confirm: (message) => confirm(message),
      rename: acts.rename,
      create: (name) => { desktopStore.createDesktop(name); },
      close: (id) => desktopStore.closeDesktop(id),
      shutdown: (id) => void desktopShutdowns.one({ id, name: desktop.name }),
      layout: (mode, id) => desktopLayouts.ask(mode, id),
      reorder: (from, to) => desktopStore.reorderDesktops(from, to),
      setHomeHost: (id, key) => desktopStore.setHomeHost(id, key),
      disconnectHost: (key, label) => performHostAct('disconnect', key, { label, confirm: (m) => confirm(m) }),
      ...(newProcess ? {
        newProcess: (id: string) => {
          desktopStore.setActiveDesktop(id);
          newProcess();
        }
      } : {})
    }
  );
  if (!items) return null;
  const row = () => document.querySelector<HTMLElement>(`[data-row-key="${CSS.escape(`desktop:${desktopId}`)}"]`);
  const mail = messagesMenuItem(desktop.processes.flatMap(terminalIdsOf), desktop.name, row);
  return [...mail, ...items];
}
