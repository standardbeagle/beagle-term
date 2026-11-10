import { describe, it, expect } from 'vitest';
import { createGridState } from './grid-state.svelte';

describe('createGridState', () => {
  it('starts unsorted on the first page', () => {
    const grid = createGridState();
    expect(grid.column).toBeNull();
    expect(grid.direction).toBe('asc');
    expect(grid.page).toBe(0);
    expect(grid.indicator('Name')).toBe('');
  });

  it('sorts ascending, then flips, and restarts at the first page', () => {
    const grid = createGridState();
    grid.page = 3;
    grid.toggle('Name');
    expect([grid.column, grid.direction, grid.page]).toEqual(['Name', 'asc', 0]);
    expect(grid.indicator('Name')).toBe(' ▲');

    grid.page = 2;
    grid.toggle('Name');
    expect([grid.column, grid.direction, grid.page]).toEqual(['Name', 'desc', 0]);
    expect(grid.indicator('Name')).toBe(' ▼');
    expect(grid.indicator('Id')).toBe('');
  });

  it('an unsortable column leaves sort and page untouched', () => {
    const grid = createGridState((key) => key === 'Status');
    grid.toggle('Name');
    grid.page = 2;
    grid.toggle('Status');
    expect([grid.column, grid.direction, grid.page]).toEqual(['Name', 'asc', 2]);
  });

  it('pages by the page size', () => {
    const grid = createGridState(undefined, 2);
    const items = [1, 2, 3, 4, 5];
    expect(grid.totalPages(items.length)).toBe(3);
    expect(grid.totalPages(0)).toBe(1);
    expect(grid.pageOf(items)).toEqual([1, 2]);
    grid.page = 2;
    expect(grid.pageOf(items)).toEqual([5]);
  });
});
