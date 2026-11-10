import { sortIndicator } from './service-grid';
import { pageItems, totalPages, toggleSort } from './process-grid';

export type SortDirection = 'asc' | 'desc';

export const GRID_PAGE_SIZE = 50;

/**
 * Sort and paging state for a grid widget. Sorting restarts at the first page.
 *
 * `unsortable` names the columns whose header does nothing — a status dot or an up/down flag has
 * no useful order. It is asked at click time, so it may read the widget's current view.
 */
export function createGridState(unsortable: (key: string) => boolean = () => false, pageSize = GRID_PAGE_SIZE) {
  let column = $state<string | null>(null);
  let direction = $state<SortDirection>('asc');
  let page = $state(0);

  return {
    get column() { return column; },
    get direction() { return direction; },
    get page() { return page; },
    set page(value: number) { page = value; },

    toggle(key: string) {
      if (unsortable(key)) return;
      ({ sortColumn: column, sortDirection: direction } = toggleSort(key, column, direction));
      page = 0;
    },
    indicator: (key: string) => sortIndicator(column, key, direction),
    totalPages: (count: number) => totalPages(count, pageSize),
    pageOf: <T>(items: T[]): T[] => pageItems(items, page, pageSize),
  };
}

export type GridState = ReturnType<typeof createGridState>;
