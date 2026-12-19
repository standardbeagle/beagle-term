/** The words of the one needs-you count (Decision 6): `1 needs you`, `2 need you`, and a line per question. */
export function needsYouCountText(n: number): string {
  return `${n} need${n === 1 ? 's' : ''} you`;
}

/** `desktop › asker: first 60 characters of what it asks · 12m` — one line of the count's tooltip. */
export function needsYouLine(q: { title: string; asker: string | null; where: string | null; since: number }, now: number): string {
  const who = [q.where, q.asker].filter(Boolean).join(' › ');
  const text = q.title.length > 60 ? `${q.title.slice(0, 59)}…` : q.title;
  const m = Math.max(0, Math.floor((now - q.since) / 60_000));
  const age = m < 1 ? 'now' : m < 60 ? `${m}m` : `${Math.floor(m / 60)}h`;
  return `${who ? `${who}: ` : ''}${text} · ${age}`;
}
