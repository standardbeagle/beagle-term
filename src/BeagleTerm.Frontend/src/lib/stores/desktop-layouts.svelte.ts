/**
 * Desktop layouts as files (docs/features/desktop-layouts.md), as the window asks for them: the dialog's state, and the calls
 * behind it. The daemon on the repository's host decides everything; here is only what it answered.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { desktopStore } from './desktop.svelte';
import { centerFocus } from './center-focus.svelte';

export interface LayoutTileWire {
  kind: 'console' | 'terminal' | 'browser' | 'file';
  name: string;
  folder?: string | null;
  host?: string | null;
  argv?: string[] | null;
  waits?: boolean | null;
  shows?: string | null;
}

export interface LayoutEntry {
  layout: { name: string; desktop?: string | null; file: string; tiles: LayoutTileWire[] };
  /** The desktop it is open as already. */
  open: { id: string; name: string; closed: boolean } | null;
}

export interface LayoutListing {
  root: string;
  trust: string;
  layouts: LayoutEntry[];
  errors: string[];
}

export interface LayoutSaved {
  root: string;
  name: string;
  file: string;
  trust: string | null;
  notes: { name: string; note: string }[];
}

interface Asked {
  mode: 'save' | 'open';
  desktopId: string;
  desktopName: string;
}

/** What the daemon takes as a layout's name, made from a desktop's. */
export function layoutNameFrom(desktopName: string): string {
  const name = desktopName.trim().toLowerCase().replace(/[^a-z0-9._-]+/g, '-').replace(/^[-.]+|[-.]+$/g, '').slice(0, 64);
  return name || 'desktop';
}

/** A word of a command as it is shown: quoted when it would not read back as one word. */
function shown(word: string): string {
  return /^[\w./:,+=@%-]+$/.test(word) ? word : `'${word.replaceAll("'", "'\\''")}'`;
}

export const commandLine = (argv: readonly string[]): string => argv.map(shown).join(' ');

/** What one entry of a layout does, in words. */
export function tileWords(t: LayoutTileWire): string {
  const where = t.host ? ` on ${t.host}` : t.folder ? ` in ${t.folder}` : '';
  if (t.kind === 'terminal') return `${t.waits === false ? 'starts at once' : 'waits for Start'}: ${commandLine(t.argv ?? [])}${where}`;
  if (t.kind === 'browser') return `shows ${t.shows}`;
  if (t.kind === 'file') return `shows the file ${t.shows}`;
  return `a console${where}`;
}

function createDesktopLayouts() {
  let asked = $state.raw<Asked | null>(null);

  const call = <T>(method: string, payload: Record<string, unknown>) => tryRequest<T>(method, payload);

  return {
    get asked() { return asked; },
    ask(mode: Asked['mode'], desktopId: string) {
      const desktop = desktopStore.desktops.find((d) => d.id === desktopId);
      if (desktop) asked = { mode, desktopId, desktopName: desktop.name };
    },
    close() { asked = null; },

    list: (desktopId: string) => call<LayoutListing>('desktop:layouts', { desktopId }),
    save: (desktopId: string, name: string, replace: boolean) =>
      call<LayoutSaved>('desktop:saveLayout', { desktopId, name, replace }),

    /** Opens a layout and brings its desktop to the front; an error's text when nothing was opened. */
    async open(desktopId: string, name: string, another: boolean): Promise<string | null> {
      const outcome = await call<{ id: string; desktops?: unknown[] }>('desktop:openLayout', { desktopId, name, another });
      if (!outcome.ok) return outcome.error.message;
      const { id, desktops = [] } = outcome.value;
      flushSync(() => {
        // The daemon also announces it to every window; whichever comes first draws it.
        if (!desktopStore.desktops.some((d) => d.id === id)) desktopStore.remote.open(id, desktops);
        if (desktopStore.desktops.some((d) => d.id === id)) desktopStore.setActiveDesktop(id);
      });
      centerFocus.request(id);
      return null;
    },

    /** The user's Start on a waiting terminal and the command it `shown`; an error's text when it did not start. */
    async start(processId: string, shown: string[]): Promise<string | null> {
      const outcome = await call<{ command?: string; args?: string[] }>('desktop:startWaiting', { processId, waiting: shown });
      if (!outcome.ok) return outcome.error.message;
      const { command, args } = outcome.value;
      if (command && args) desktopStore.remote.startWaiting(processId, command, args);
      return null;
    }
  };
}

export const desktopLayouts = createDesktopLayouts();
