import { describe, expect, it } from 'vitest';
import { layoutTree } from './assign';
import { sheetSections } from './sheet';
import { keyLabel } from './keys';
import { LEADER_GROUPS } from './tree';

describe('the cheat sheet', () => {
  const layout = layoutTree({ groups: LEADER_GROUPS });
  const sections = sheetSections(layout, (c) => keyLabel(c));

  it('lists every command of the tree under its keys', () => {
    const listed = new Set(sections.flatMap((s) => s.rows.map((r) => r.id)));
    const missing = LEADER_GROUPS.flatMap((g) => g.items).filter((i) => !listed.has(i.id));
    expect(missing).toEqual([]);
  });

  it('spells a nested command as its group key then its own', () => {
    const pane = sections.find((s) => s.title.endsWith('+pane'))!;
    const groupKey = pane.title.split(' ')[0];
    expect(pane.rows.every((r) => r.keys.startsWith(`${groupKey} `))).toBe(true);
  });
});
