/** The command tree as rows: what the cheat sheet prints and the keyboard help lists. Pure. */
import type { LeaderLayout, LeaderLevel } from './assign';

export interface SheetRow {
  /** The keys after the leader, as printed (`j s`). */
  keys: string;
  id: string;
  label: string;
  detail?: string;
}

export interface SheetSection {
  title: string;
  rows: SheetRow[];
}

export function sheetSections(layout: LeaderLayout, keyLabel: (code: string) => string): SheetSection[] {
  const rows = (level: LeaderLevel, prefix: string): SheetRow[] => [
    ...level.entries.flatMap((e) => e.kind === 'leaf'
      ? [{ keys: `${prefix}${keyLabel(e.code)}`, id: e.leaf.id, label: e.leaf.label, ...(e.leaf.detail ? { detail: e.leaf.detail } : {}) }]
      : []),
  ];
  const root = layout.root;
  const sections: SheetSection[] = [{
    title: 'One key',
    rows: [...rows(root, ''), ...root.fixed.map((f) => ({ keys: f.glyph, id: f.id, label: f.label }))],
  }];
  for (const e of root.entries) {
    if (e.kind !== 'group') continue;
    sections.push({ title: `${keyLabel(e.code)}  +${e.group.label}`, rows: rows(e.group, `${keyLabel(e.code)} `) });
  }
  return sections;
}
