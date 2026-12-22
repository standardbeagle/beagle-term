/**
 * What this window changed wins over anything older.
 *
 * Every edit is on screen before its daemon has it, and every `desktop.changed` carries the FULL rows of its desktops,
 * whoever made it. So a change announced just before this window's edit reached the daemon still holds the old value of
 * what was edited, and it arrives after the edit was made. Applied, it undid the edit: a terminal brought back from the
 * dock went back onto it. The echo that would have put it right is this window's own, and is skipped.
 *
 * Revisions say what is older. A thing this window edited (`key`) takes a value from a row only when no edit of it is
 * unconfirmed, and the row is newer than the last edit the daemon confirmed. States: docs/states/own-edits.md.
 */

/** How long after its reply an edit waits for its echo: a write that changed nothing is not announced at all. */
export const ECHO_WAIT_MS = 5_000;
const CONFIRMED_MAX = 512;

export interface RowsAt {
  instance: string;
  rev: number;
}

export function editKeys(type: string, payload: Record<string, unknown>): string[] {
  const id = (v: unknown) => (typeof v === 'string' && v ? v : null);
  switch (type) {
    case 'desktop:setPlacement':
    case 'desktop:moveProcess':
    case 'desktop:removeProcess': {
      const p = id(payload.processId);
      return p ? [`process:${p}`] : [];
    }
    case 'desktop:addProcess': {
      const p = id((payload.process as { id?: unknown } | undefined)?.id);
      return p ? [`process:${p}`] : [];
    }
    case 'desktop:rename': return id(payload.id) ? [`name:${payload.id}`] : [];
    case 'desktop:setDockColumns': return id(payload.desktopId) ? [`columns:${payload.desktopId}`] : [];
    case 'desktop:close': return id(payload.id) ? [`tab:${payload.id}`] : [];
    default: return [];
  }
}

export function createOwnEdits() {
  /** Edits the daemon has not confirmed yet, by their origin id. */
  const open = new Map<string, { keys: string[]; timer?: ReturnType<typeof setTimeout>; heldBack: boolean }>();
  /** The revision each key's last confirmed edit has. Bounded, oldest out. */
  const confirmed = new Map<string, RowsAt>();
  let onHeldBack: (() => void) | null = null;

  /** An edit that is over without an echo: what was held back for it may be the truth, so it is asked for again. */
  function drop(id: string): void {
    const edit = open.get(id);
    if (!edit) return;
    clearTimeout(edit.timer);
    open.delete(id);
    if (edit.heldBack) onHeldBack?.();
  }

  return {
    sent(id: string, keys: string[]): void {
      if (keys.length > 0) open.set(id, { keys, heldBack: false });
    },
    /** The daemon answered. The echo comes on another path, before or after. */
    answered(id: string, landed: boolean): void {
      const edit = open.get(id);
      if (!edit) return;
      if (!landed) return drop(id);
      edit.timer = setTimeout(() => drop(id), ECHO_WAIT_MS);
    },
    /** The daemon's announcement of this window's own edit: rows from here on have it. */
    echoed(id: string, at: RowsAt): void {
      const edit = open.get(id);
      if (!edit) return;
      clearTimeout(edit.timer);
      open.delete(id);
      for (const key of edit.keys) {
        confirmed.delete(key);
        confirmed.set(key, at);
      }
      while (confirmed.size > CONFIRMED_MAX) confirmed.delete(confirmed.keys().next().value!);
    },
    /** Whether a row as of `at` may change `key` here. */
    mayApply(key: string, at: RowsAt): boolean {
      let held = false;
      for (const edit of open.values()) {
        if (edit.keys.includes(key)) { edit.heldBack = true; held = true; }
      }
      if (held) return false;
      const last = confirmed.get(key);
      return !last || last.instance !== at.instance || at.rev > last.rev;
    },
    /** Called when rows were held back for an edit that then never came. */
    whenHeldBack(ask: () => void): () => void {
      onHeldBack = ask;
      return () => { if (onHeldBack === ask) onHeldBack = null; };
    },
    reset(): void {
      for (const edit of open.values()) clearTimeout(edit.timer);
      open.clear();
      confirmed.clear();
    }
  };
}

export const ownLayoutEdits = createOwnEdits();
