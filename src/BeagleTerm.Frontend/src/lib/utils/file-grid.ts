import { sortItems, sortIndicator } from './service-grid';
import { pageItems, totalPages, toggleSort } from './process-grid';

export { sortItems, sortIndicator, pageItems, totalPages, toggleSort };

export type ViewType = 'files' | 'search' | 'diskUsage';

export interface FileEntryData {
  Name: string;
  FullPath: string;
  Size: number;
  SizeHuman: string;
  Modified: string;
  Extension: string | null;
  IsDirectory: boolean;
  IsHidden: boolean;
  Permissions: string | null;
  MatchLine?: string;
  MatchLineNumber?: number;
  FileCount?: number;
  DirectoryCount?: number;
}

export interface ColumnDef {
  key: string;
  label: string;
  numeric: boolean;
  mono: boolean;
}

export const fileColumns: ColumnDef[] = [
  { key: 'Name', label: 'Name', numeric: false, mono: false },
  { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
  { key: 'Modified', label: 'Modified', numeric: false, mono: false },
  { key: 'Extension', label: 'Ext', numeric: false, mono: false },
  { key: 'Permissions', label: 'Perms', numeric: false, mono: true },
];

export const searchColumns: ColumnDef[] = [
  { key: 'Name', label: 'Name', numeric: false, mono: false },
  { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
  { key: 'Modified', label: 'Modified', numeric: false, mono: false },
  { key: 'Extension', label: 'Ext', numeric: false, mono: false },
  { key: 'MatchLineNumber', label: 'Line', numeric: true, mono: true },
  { key: 'MatchLine', label: 'Match', numeric: false, mono: true },
];

export const diskUsageColumns: ColumnDef[] = [
  { key: 'Name', label: 'Name', numeric: false, mono: false },
  { key: 'SizeHuman', label: 'Size', numeric: true, mono: true },
  { key: 'FileCount', label: 'Files', numeric: true, mono: false },
  { key: 'DirectoryCount', label: 'Dirs', numeric: true, mono: false },
];

/** Determine which view to render based on the shape of the first item. */
export function detectViewType(items: readonly object[]): ViewType {
  if (items.length === 0) return 'files';
  const first = items[0] as Record<string, unknown>;
  if (first.MatchLine !== undefined || first.MatchLineNumber !== undefined) return 'search';
  if (first.FileCount !== undefined || first.DirectoryCount !== undefined) return 'diskUsage';
  return 'files';
}

/** Return the column definitions for a given view type. */
export function columnsForView(vt: ViewType): ColumnDef[] {
  switch (vt) {
    case 'search': return searchColumns;
    case 'diskUsage': return diskUsageColumns;
    default: return fileColumns;
  }
}

/** Return the human-readable label for an item count display. */
export function viewLabel(vt: ViewType): string {
  if (vt === 'diskUsage') return 'entries';
  return 'items';
}

/** Format a date value for display. */
export function formatModified(value: unknown): string {
  if (!value) return '';
  const d = new Date(String(value));
  if (isNaN(d.getTime())) return String(value);
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })
    + ' ' + d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
}

/** Extract the display value for a file grid cell. */
export function getCellValue(item: object, key: string): string {
  const value = (item as Record<string, unknown>)[key];
  if (value === null || value === undefined) return '';
  if (key === 'Modified') return formatModified(value);
  return String(value);
}
