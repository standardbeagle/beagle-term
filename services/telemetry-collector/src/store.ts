/**
 * D1 access. Every write that changes a raw row changes the aggregates in the same `batch()` (one
 * transaction), so the aggregates are always exactly the sum of the raw rows they came from — and a
 * delete, which subtracts the deleted rows' share, leaves nothing of an install behind.
 */

export interface Batch {
  schema: 1;
  installId: string;
  day: string;
  app: { version: string; channel: string; install: string; os: string; osVersion: string; arch: string };
  features?: Record<string, string>;
  perf?: Record<string, Record<string, string>>;
  errors?: { process: string; type: string; frames: string[]; count: string }[];
}

/** The lower bound of a count range ("2-4" → 2, "100+" → 100). The schema allows nothing else. */
export function rangeMin(range: string): number {
  const n = Number.parseInt(range, 10);
  return Number.isFinite(n) && n > 0 ? n : 0;
}

/** Statements adding (sign 1) or removing (sign -1) one batch's share of the aggregates. */
export function aggregateStatements(db: D1Database, b: Batch, sign: 1 | -1): D1PreparedStatement[] {
  const a = b.app;
  const out: D1PreparedStatement[] = [
    db.prepare(
      `INSERT INTO agg_installs (day, version, channel, install, os, os_version, arch, installs)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?)
       ON CONFLICT (day, version, channel, install, os, os_version, arch)
       DO UPDATE SET installs = installs + excluded.installs`,
    ).bind(b.day, a.version, a.channel, a.install, a.os, a.osVersion, a.arch, sign),
  ];
  for (const [feature, range] of Object.entries(b.features ?? {})) {
    out.push(
      db.prepare(
        `INSERT INTO agg_features (day, version, os, feature, count_range, installs, events_min)
         VALUES (?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT (day, version, os, feature, count_range)
         DO UPDATE SET installs = installs + excluded.installs, events_min = events_min + excluded.events_min`,
      ).bind(b.day, a.version, a.os, feature, range, sign, sign * rangeMin(range)),
    );
  }
  for (const [metric, durations] of Object.entries(b.perf ?? {})) {
    for (const [duration, range] of Object.entries(durations)) {
      out.push(
        db.prepare(
          `INSERT INTO agg_perf (day, version, os, metric, duration, installs, events_min)
           VALUES (?, ?, ?, ?, ?, ?, ?)
           ON CONFLICT (day, version, os, metric, duration)
           DO UPDATE SET installs = installs + excluded.installs, events_min = events_min + excluded.events_min`,
        ).bind(b.day, a.version, a.os, metric, duration, sign, sign * rangeMin(range)),
      );
    }
  }
  for (const e of b.errors ?? []) {
    out.push(
      db.prepare(
        `INSERT INTO agg_errors (day, version, os, process, type, frames, installs, events_min)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT (day, version, os, process, type, frames)
         DO UPDATE SET installs = installs + excluded.installs, events_min = events_min + excluded.events_min`,
      ).bind(b.day, a.version, a.os, e.process, e.type, e.frames.join(' > '), sign, sign * rangeMin(e.count)),
    );
  }
  return out;
}

const PRUNE_EMPTY = [
  'DELETE FROM agg_installs WHERE installs <= 0',
  'DELETE FROM agg_features WHERE installs <= 0',
  'DELETE FROM agg_perf WHERE installs <= 0',
  'DELETE FROM agg_errors WHERE installs <= 0',
];

/** Stores a validated batch, replacing the same install's row for the same day (and its share). */
export async function putBatch(db: D1Database, b: Batch, now: number): Promise<void> {
  const old = await db
    .prepare('SELECT body FROM batches WHERE install_id = ? AND day = ?')
    .bind(b.installId, b.day)
    .first<{ body: string }>();
  const statements: D1PreparedStatement[] = [];
  if (old) statements.push(...aggregateStatements(db, JSON.parse(old.body) as Batch, -1));
  statements.push(...aggregateStatements(db, b, 1));
  statements.push(
    db.prepare(
      `INSERT INTO batches (install_id, day, received_at, version, os, body) VALUES (?, ?, ?, ?, ?, ?)
       ON CONFLICT (install_id, day) DO UPDATE SET received_at = excluded.received_at,
         version = excluded.version, os = excluded.os, body = excluded.body`,
    ).bind(b.installId, b.day, now, b.app.version, b.app.os, JSON.stringify(b)),
  );
  if (old) statements.push(...PRUNE_EMPTY.map((q) => db.prepare(q)));
  await db.batch(statements);
}

/** Removes every raw row of an install and its share of the aggregates. Returns how many rows went. */
export async function deleteInstall(db: D1Database, installId: string): Promise<number> {
  const rows = await db
    .prepare('SELECT body FROM batches WHERE install_id = ?')
    .bind(installId)
    .all<{ body: string }>();
  const statements: D1PreparedStatement[] = [];
  for (const r of rows.results) statements.push(...aggregateStatements(db, JSON.parse(r.body) as Batch, -1));
  statements.push(db.prepare('DELETE FROM batches WHERE install_id = ?').bind(installId));
  statements.push(db.prepare('DELETE FROM rate WHERE key = ?').bind(`batch:${installId}`));
  statements.push(...PRUNE_EMPTY.map((q) => db.prepare(q)));
  await db.batch(statements);
  return rows.results.length;
}

export async function putFeedback(db: D1Database, kind: string, body: unknown, now: number): Promise<void> {
  await db
    .prepare('INSERT INTO feedback (received_at, kind, body) VALUES (?, ?, ?)')
    .bind(now, kind, JSON.stringify(body))
    .run();
}

/**
 * Counts one request against a fixed window and says whether it is within `limit`. The counter row is
 * written before the answer, so a refused request still counts (a client hammering stays refused).
 */
export async function withinRate(db: D1Database, key: string, limit: number, windowSeconds: number, now: number): Promise<boolean> {
  const windowStart = now - (now % windowSeconds);
  const row = await db
    .prepare(
      `INSERT INTO rate (key, window_start, n) VALUES (?, ?, 1)
       ON CONFLICT (key, window_start) DO UPDATE SET n = n + 1
       RETURNING n`,
    )
    .bind(key, windowStart)
    .first<{ n: number }>();
  return (row?.n ?? 1) <= limit;
}

export const RAW_RETENTION_SECONDS = 90 * 24 * 3600;

/** The daily sweep: raw rows and feedback past 90 days, rate counters past a day. Aggregates stay. */
export async function expire(db: D1Database, now: number): Promise<{ batches: number; feedback: number }> {
  const cutoff = now - RAW_RETENTION_SECONDS;
  const [b, f] = await db.batch([
    db.prepare('DELETE FROM batches WHERE received_at < ?').bind(cutoff),
    db.prepare('DELETE FROM feedback WHERE received_at < ?').bind(cutoff),
    db.prepare('DELETE FROM rate WHERE window_start < ?').bind(now - 24 * 3600),
  ]);
  return { batches: b.meta.changes ?? 0, feedback: f.meta.changes ?? 0 };
}

export const AGGREGATE_KINDS = {
  installs: 'agg_installs',
  features: 'agg_features',
  perf: 'agg_perf',
  errors: 'agg_errors',
} as const;
export type AggregateKind = keyof typeof AGGREGATE_KINDS;
export const MAX_AGGREGATE_ROWS = 10_000;

export async function readAggregates(db: D1Database, kind: AggregateKind, from: string, to: string) {
  const table = AGGREGATE_KINDS[kind];
  const rows = await db
    .prepare(`SELECT * FROM ${table} WHERE day >= ? AND day <= ? AND installs > 0 ORDER BY day LIMIT ?`)
    .bind(from, to, MAX_AGGREGATE_ROWS + 1)
    .all<Record<string, unknown>>();
  const truncated = rows.results.length > MAX_AGGREGATE_ROWS;
  return { rows: rows.results.slice(0, MAX_AGGREGATE_ROWS), truncated };
}
