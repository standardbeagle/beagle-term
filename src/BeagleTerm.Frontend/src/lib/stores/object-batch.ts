import type { ColumnDef, ObjectActionDef, ObjectData } from '$lib/types';

/**
 * The `sm:objects` payload (the daemon's `ObjectRowFrames`): an execution's rows, with each distinct column and
 * action list sent once in `columnSets` / `actionSets` and named per row by `columnsRef` / `actionsRef` (parallel
 * to `data`; `-1` = the row carries its own). An `ls` row's lists were about half its bytes.
 */
export interface SmObjectsPayload {
  sessionId: string;
  executionId: string;
  data: ObjectData[];
  columnSets?: ColumnDef[][];
  actionSets?: ObjectActionDef[][];
  columnsRef?: number[];
  actionsRef?: number[];
}

/**
 * Puts each row's shared lists back, in place, so everything downstream reads a complete `ObjectData` exactly as
 * a per-row `sm:object` carried it. Rows of one set share one array; nothing downstream mutates them. Idempotent
 * (a held batch replayed after `sm:exec:started` is expanded again harmlessly). A batch without the sets (an older
 * daemon) is returned as is.
 */
export function expandObjectsBatch(payload: SmObjectsPayload): ObjectData[] {
  const { data, columnSets, actionSets, columnsRef, actionsRef } = payload;
  if (!columnSets && !actionSets) return data;
  for (let i = 0; i < data.length; i++) {
    const row = data[i];
    const c = columnsRef?.[i] ?? -1;
    if (c >= 0 && row.columns === undefined && columnSets?.[c]) row.columns = columnSets[c];
    const a = actionsRef?.[i] ?? -1;
    if (a >= 0 && row.actions === undefined && actionSets?.[a]) row.actions = actionSets[a];
  }
  return data;
}
