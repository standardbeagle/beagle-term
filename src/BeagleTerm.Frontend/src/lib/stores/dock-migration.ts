import { send } from '$lib/stores/messages';
import { tryRequest } from '$lib/stores/rpc';

const KEY_MIGRATED = 'dock.migrated';

/** A process as its desktop's owner lists it: only what the migration reads. */
export interface ListedProcess {
  id: string;
  placement?: { kind?: string | null } | null;
}

/** A desktop row as its owner lists it, with all of its processes. */
export interface ListedDesktop {
  id: string;
  processes?: readonly ListedProcess[] | null;
}

/** The one-time move of the window's own dock record to the daemons that own its desktops (see dock.svelte.ts's header). */
export function createDockMigration(isDocked: (desktopId: string, processId: string) => boolean) {
  /**
   * The window's pre-placement dock record still to be moved to the daemons, by the desktop each id was docked on.
   * Null while the prefs are not read, and once there is nothing to move (`migrationOver`).
   */
  let migration: Map<string, string[]> | null = null;
  /** Aborted when the store is cleaned up. Set with `migration`. */
  let lifetime: AbortSignal | null = null;
  let migrationOver = false;
  /** Migration writes not yet answered, and whether any of this start's was refused. */
  let migrationWrites = 0;
  let migrationRefused = false;
  /** The latest row each owner listed, by desktop id (plain: never rendered). */
  const listedRows = new Map<string, readonly ListedProcess[]>();

  /**
   * Desktops as their owner listed them (restore, a host's listing, a desktop.changed row), each row with ALL of its
   * processes. Feeds the one-time migration; rows that arrive before the prefs are kept for it.
   */
  function desktopsListed(rows: readonly ListedDesktop[]): void {
    if (migrationOver) return;
    for (const row of rows) listedRows.set(row.id, row.processes ?? []);
    migratePending();
  }

  /** Reads `dock.migrated` once the record has loaded; an unmigrated record becomes `migration`. */
  async function load(signal: AbortSignal, record: () => ReadonlyMap<string, string[]>): Promise<void> {
    lifetime = signal;
    const migrated = await tryRequest<{ key: string; value: string | null }>(
      'ui:pref:get', { key: KEY_MIGRATED },
      { resultTypes: ['ui:pref:value'], errorTypes: ['ui:pref:error'], signal }
    );
    if (signal.aborted) return;
    if (!migrated.ok || migrated.value.value === '1') { endMigration(); return; }
    migration = new Map([...record()].map(([d, ids]) => [d, [...ids]]));
    migratePending();
  }

  /**
   * Moves the record's docked processes to the daemons that own them: each becomes a `drawer` placement, written only
   * for a process its desktop's listed row holds with no placement yet. `dock.migrated` is set when every recorded
   * desktop has been listed and every write accepted; a refusal leaves it unset, so the next start retries.
   */
  function migratePending(): void {
    const signal = lifetime;
    if (!migration || !signal) return;
    for (const [desktopId, ids] of [...migration]) {
      const listed = listedRows.get(desktopId);
      if (!listed) continue;
      migration.delete(desktopId);
      for (const processId of ids) {
        // Moved to another desktop while this window was closed: it is in that one's row, still with no placement.
        const row = listed.find((p) => p.id === processId) ?? listedElsewhere(processId);
        // Absent: its owner has no such process. Placed: the daemon already holds where it sits. Not docked here any
        // more: the user took it out while the listing was on its way.
        if (!row || row.placement?.kind || !isDocked(desktopId, processId)) continue;
        migrationWrites += 1;
        void tryRequest('desktop:setPlacement', { processId, placement: 'drawer' }, { signal }).then((o) => {
          if (signal.aborted) return;
          migrationWrites -= 1;
          if (!o.ok) migrationRefused = true;
          finishMigration();
        });
      }
    }
    finishMigration();
  }

  function listedElsewhere(processId: string): ListedProcess | undefined {
    for (const processes of listedRows.values()) {
      const row = processes.find((p) => p.id === processId);
      if (row) return row;
    }
    return undefined;
  }

  function finishMigration(): void {
    if (!migration || migration.size > 0 || migrationWrites > 0) return;
    if (migrationRefused) console.warn('[dock] some docked processes could not be moved to their desktops; will retry next start');
    else send('ui:pref:set', { key: KEY_MIGRATED, value: '1' });
    endMigration();
  }

  /** Nothing more to move in this window's life: the rows are not kept. */
  function endMigration(): void {
    migration = null;
    migrationOver = true;
    listedRows.clear();
  }

  return {
    load,
    desktopsListed,
    end: endMigration,
    /** The store starts afresh: a later record may be moved again. */
    reset(): void {
      endMigration();
      lifetime = null;
      migrationOver = false;
      migrationWrites = 0;
      migrationRefused = false;
    }
  };
}
