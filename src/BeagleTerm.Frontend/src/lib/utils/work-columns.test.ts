import { describe, expect, it } from 'vitest';
import { drawnColumns, type DockColumn, type DockView } from './dock-columns';
import { placeWork, WORK_COLUMN } from './work-columns';
import type { WorkView } from './work-items';

const minis: DockColumn = { id: 'main', type: 'preview' };
const icons: DockColumn = { id: 'c-1', type: 'compact' };
const place = (columns: DockColumn[], view: DockView, hidden: string[] = [], held: WorkView[] = ['mini', 'icon']) => {
  const r = placeWork(drawnColumns(columns, view, hidden), columns, view, (id) => hidden.includes(id), new Set(held));
  return { ids: r.drawn.map((d) => d.column.id), at: r.at };
};

describe('where background work is drawn', () => {
  it("goes in the desktop's own columns: minis with the minis, icons with the icons", () => {
    expect(place([minis, icons], 'both')).toEqual({ ids: ['main', 'c-1'], at: { mini: 'main', icon: 'c-1' } });
  });

  it('gets a column of its kind where the desktop has none, while there is something in it', () => {
    expect(place([minis], 'both')).toEqual({ ids: ['main', WORK_COLUMN.icon], at: { mini: 'main', icon: WORK_COLUMN.icon } });
    expect(place([icons], 'both').ids).toEqual([WORK_COLUMN.mini, 'c-1']);
    expect(place([minis], 'both', [], ['mini']).ids).toEqual(['main']);
  });

  it('is hidden with the column the user closed, not moved to another', () => {
    expect(place([minis, icons], 'both', ['c-1'])).toEqual({ ids: ['main'], at: { mini: 'main', icon: null } });
    expect(place([minis], 'both', [WORK_COLUMN.icon])).toEqual({ ids: ['main'], at: { mini: 'main', icon: null } });
  });

  it('is all in the one column of a view, or nowhere when that is closed', () => {
    expect(place([minis, icons], 'icons')).toEqual({ ids: ['view:icons'], at: { mini: 'view:icons', icon: 'view:icons' } });
    expect(place([minis], 'minis', ['view:minis'])).toEqual({ ids: [], at: { mini: null, icon: null } });
  });
});
