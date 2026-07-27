export type ViewType = 'symbols' | 'functions' | 'types' | 'searchResults' | 'complexity' | 'projectStats';

export interface ColumnDef {
  key: string;
  label: string;
  numeric: boolean;
}

export const symbolColumns: ColumnDef[] = [
  { key: 'Kind', label: 'Kind', numeric: false },
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'Language', label: 'Lang', numeric: false },
  { key: 'FilePath', label: 'File', numeric: false },
  { key: 'Line', label: 'Line', numeric: true },
  { key: 'Visibility', label: 'Visibility', numeric: false },
];

export const functionColumns: ColumnDef[] = [
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'CyclomaticComplexity', label: 'CC', numeric: true },
  { key: 'LinesOfCode', label: 'LOC', numeric: true },
  { key: 'NestingDepth', label: 'Nest', numeric: true },
  { key: 'ParameterCount', label: 'Params', numeric: true },
  { key: 'Language', label: 'Lang', numeric: false },
  { key: 'FilePath', label: 'File', numeric: false },
  { key: 'Line', label: 'Line', numeric: true },
];

export const typeColumns: ColumnDef[] = [
  { key: 'Kind', label: 'Kind', numeric: false },
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'MemberCount', label: 'Members', numeric: true },
  { key: 'MethodCount', label: 'Methods', numeric: true },
  { key: 'PropertyCount', label: 'Props', numeric: true },
  { key: 'Language', label: 'Lang', numeric: false },
  { key: 'FilePath', label: 'File', numeric: false },
  { key: 'Line', label: 'Line', numeric: true },
];

export const searchColumns: ColumnDef[] = [
  { key: 'FilePath', label: 'File', numeric: false },
  { key: 'Line', label: 'Line', numeric: true },
  { key: 'MatchText', label: 'Match', numeric: false },
  { key: 'EnclosingSymbol', label: 'Symbol', numeric: false },
  { key: 'Language', label: 'Lang', numeric: false },
];

/** Determine which view to render based on the shape of data. */
export function detectViewType(data: Record<string, unknown>, items: Record<string, unknown>[]): ViewType {
  if (data.TotalLines !== undefined && data.FunctionCount !== undefined) return 'complexity';
  if (items.length === 0) {
    if (data.TotalFiles !== undefined || data.totalFiles !== undefined) return 'projectStats';
    return 'symbols';
  }
  const first = items[0];
  if (first.CyclomaticComplexity !== undefined && first.ParameterCount !== undefined) return 'functions';
  if (first.MemberCount !== undefined && first.MethodCount !== undefined) return 'types';
  if (first.MatchText !== undefined && first.Query !== undefined) return 'searchResults';
  if (first.Kind !== undefined && first.FilePath !== undefined) return 'symbols';
  return 'symbols';
}

/** Return the column definitions for a given view type. */
export function columnsForView(vt: ViewType): ColumnDef[] {
  switch (vt) {
    case 'functions': return functionColumns;
    case 'types': return typeColumns;
    case 'searchResults': return searchColumns;
    default: return symbolColumns;
  }
}

/** Return the human-readable label for a view type. */
export function viewLabel(vt: ViewType): string {
  switch (vt) {
    case 'symbols': return 'symbols';
    case 'functions': return 'functions';
    case 'types': return 'types';
    case 'searchResults': return 'results';
    case 'complexity': return 'complexity';
    case 'projectStats': return 'project stats';
  }
}

/** Extract a filename from a full path. */
export function fileName(path: unknown): string {
  if (!path) return '-';
  const s = String(path);
  const idx = Math.max(s.lastIndexOf('/'), s.lastIndexOf('\\'));
  return idx >= 0 ? s.substring(idx + 1) : s;
}

/** Return a CSS color variable based on cyclomatic complexity. */
export function complexityColor(cc: unknown): string {
  const n = Number(cc);
  if (isNaN(n) || n <= 5) return 'var(--accent-green, #22c55e)';
  if (n <= 10) return 'var(--accent-blue, #3b82f6)';
  if (n <= 20) return 'var(--accent-orange, #f97316)';
  return 'var(--accent-red, #ef4444)';
}

/** Return a bar width percentage (0-100) for a complexity value. */
export function complexityBarWidth(cc: unknown): number {
  const n = Number(cc);
  if (isNaN(n) || n <= 0) return 0;
  return Math.min(n * 4, 100);
}

/** Return a single-character icon for a symbol kind. */
export function kindIcon(kind: unknown): string {
  switch (String(kind)) {
    case 'Class': return 'C';
    case 'Interface': return 'I';
    case 'Struct': return 'S';
    case 'Enum': return 'E';
    case 'Record': return 'R';
    case 'Function': case 'Method': return 'f';
    case 'Property': return 'p';
    case 'Field': return 'F';
    case 'Constructor': return 'c';
    case 'Namespace': return 'N';
    case 'Module': return 'M';
    case 'Variable': case 'Constant': return 'v';
    default: return '?';
  }
}

/** Format a cell value for display in the grid. */
export function getCellValue(item: Record<string, unknown>, key: string): string {
  if (key === 'FilePath') return fileName(item.FilePath);
  if (key === 'CyclomaticComplexity') return '';
  if (key === 'Kind') return '';
  const value = item[key];
  if (value === null || value === undefined) return '-';
  return String(value);
}

/** Return a sort direction indicator character. */
export function sortIndicator(sortColumn: string | null, colKey: string, sortDirection: 'asc' | 'desc'): string {
  if (sortColumn !== colKey) return '';
  return sortDirection === 'asc' ? ' \u25B2' : ' \u25BC';
}

/** Sort items by a column key and direction. */
export function sortItems(
  items: Record<string, unknown>[],
  sortColumn: string | null,
  sortDirection: 'asc' | 'desc',
): Record<string, unknown>[] {
  if (!sortColumn) return items;
  const col = sortColumn;
  const dir = sortDirection === 'asc' ? 1 : -1;
  return [...items].sort((a, b) => {
    const va = a[col];
    const vb = b[col];
    if (va === null || va === undefined) return dir;
    if (vb === null || vb === undefined) return -dir;
    if (typeof va === 'number' && typeof vb === 'number') return (va - vb) * dir;
    return String(va).localeCompare(String(vb)) * dir;
  });
}

/** Flatten nested data into key-value pairs for project stats display. */
export function flattenProjectStats(data: Record<string, unknown>): [string, string][] {
  const entries: [string, string][] = [];
  for (const [key, val] of Object.entries(data)) {
    if (key === 'Items' || key === 'ItemCount' || key === 'Error') continue;
    if (typeof val === 'object' && val !== null) {
      for (const [subKey, subVal] of Object.entries(val as Record<string, unknown>)) {
        entries.push([subKey, String(subVal)]);
      }
    } else {
      entries.push([key, String(val)]);
    }
  }
  return entries;
}
