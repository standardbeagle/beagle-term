/** The command tree as rows: what the cheat sheet prints and the keyboard help lists. Pure. */
import type { LeaderLayout, LeaderLevel } from './assign';

export interface SheetRow {
  /** The keys after the leader, as printed (`j s`). */
  keys: string;
  id: string;
  label: string;
  detail?: string;
  /** The single key that also runs it. */
  also?: string;
  /** It asks before it acts. */
  asks?: boolean;
}

export interface SheetSection {
  title: string;
  rows: SheetRow[];
}

export function sheetSections(layout: LeaderLayout, keyLabel: (code: string) => string): SheetSection[] {
  const rows = (level: LeaderLevel, prefix: string): SheetRow[] => level.entries.flatMap((e) => e.kind === 'leaf'
    ? [{ keys: `${prefix}${keyLabel(e.code)}`, id: e.leaf.id, label: e.leaf.label, ...(e.leaf.confirm ? { asks: true } : {}), ...(e.leaf.detail ? { detail: e.leaf.detail } : {}) }]
    : []);
  const root = layout.root;
  const single = rows(root, '');
  const shortcut = new Map(single.map((r) => [r.id, r.keys]));
  // The arrows and the digits are one row each: nine "Desktop n" rows said nothing more.
  const arrows = root.fixed.filter((f) => f.key.startsWith('Arrow'));
  const digits = root.fixed.filter((f) => /^[1-9]$/.test(f.key));
  const fixed: SheetRow[] = [
    ...(arrows.length ? [{ keys: arrows.map((f) => f.glyph).join(' '), id: 'pane:focus', label: 'Focus a pane' }] : []),
    ...(digits.length ? [{ keys: `${digits[0].glyph}–${digits[digits.length - 1].glyph}`, id: 'desktop:switch', label: 'Desktop by number' }] : []),
    ...root.fixed.filter((f) => !arrows.includes(f) && !digits.includes(f)).map((f) => ({ keys: f.glyph, id: f.id, label: f.label })),
  ];
  const sections: SheetSection[] = [{ title: 'One key', rows: [...single, ...fixed] }];
  for (const e of root.entries) {
    if (e.kind !== 'group') continue;
    sections.push({
      title: `${keyLabel(e.code)}  +${e.group.label}`,
      rows: rows(e.group, `${keyLabel(e.code)} `).map((r) => shortcut.has(r.id) ? { ...r, also: shortcut.get(r.id) } : r),
    });
  }
  return sections;
}
