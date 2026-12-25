/**
 * The window-wide reach into the active CLI's entry (docs/features/cli.md): `Ctrl+Alt+H` opens its target dialog and
 * `Ctrl+Alt+1…9` retarget it from anywhere, an inline terminal included. The entry registers itself while it is the
 * active desktop's; the App dispatches keybindings here. It also holds the CLI's waiting rows (commands accepted for
 * a machine still connecting) until their shell is up.
 */
import { SvelteMap } from 'svelte/reactivity';

interface EntryHandlers {
  openTarget: () => void;
  retarget: (n: number) => Promise<boolean>;
}

export interface WaitingRow {
  machine: string;
  command: string;
  since: number;
  /** A restored row that asks before it runs (`Still run?`), or one whose lease ended (`state unknown`). */
  question?: string;
  actions?: { label: string; run: () => void }[];
}

function createConsoleUi() {
  let entry: EntryHandlers | null = null;
  let connectOtherHandler: (() => void) | null = null;
  let diagnoseHandler: ((uri: string) => void) | null = null;
  const waiting = new SvelteMap<string, WaitingRow[]>();

  function dropWaiting(cliId: string, find: (rows: WaitingRow[]) => number): void {
    const rows = waiting.get(cliId) ?? [];
    const i = find(rows);
    if (i < 0) return;
    const next = rows.filter((_, j) => j !== i);
    if (next.length > 0) waiting.set(cliId, next);
    else waiting.delete(cliId);
  }

  return {
    /** The active desktop's entry, while it is mounted. Returns the unregister. */
    register(handlers: EntryHandlers): () => void {
      entry = handlers;
      return () => {
        if (entry === handlers) entry = null;
      };
    },

    /** `Ctrl+Alt+H`. False when no CLI entry is active. */
    openTarget(): boolean {
      if (!entry) return false;
      entry.openTarget();
      return true;
    },

    /** `Ctrl+Alt+N`. False when no CLI entry is active or no machine has that number. */
    async retarget(n: number): Promise<boolean> {
      return entry ? entry.retarget(n) : false;
    },

    /** What `Connect to another machine…` opens (the Connection picker's Host box). */
    setConnectOther(handler: (() => void) | null): void {
      connectOtherHandler = handler;
    },

    connectOther(): void {
      connectOtherHandler?.();
    },

    /** What a failed machine's `Test connection` opens (the connection test, on its URI). */
    setDiagnose(handler: ((uri: string) => void) | null): void {
      diagnoseHandler = handler;
    },

    /** False when nothing can open the connection test (it is then not offered). */
    canDiagnose(): boolean {
      return diagnoseHandler !== null;
    },

    diagnose(uri: string): void {
      diagnoseHandler?.(uri);
    },

    waitingOf(cliId: string): WaitingRow[] {
      return waiting.get(cliId) ?? [];
    },

    /** Returns what takes this very row away again: two machines can wait for the same command. */
    noteWaiting(cliId: string, machine: string, command: string, ask?: Pick<WaitingRow, 'question' | 'actions'>): () => void {
      const row: WaitingRow = { machine, command, since: Date.now(), ...(ask ?? {}) };
      waiting.set(cliId, [...(waiting.get(cliId) ?? []), row]);
      return () => dropWaiting(cliId, (rows) => rows.indexOf(row));
    },

    clearWaiting(cliId: string, command: string): void {
      dropWaiting(cliId, (rows) => rows.findIndex((r) => r.command === command));
    }
  };
}

export const consoleUi = createConsoleUi();
