import { sortItems, sortIndicator } from './service-grid';
import { pageItems, totalPages, toggleSort } from './process-grid';

export { sortItems, sortIndicator, pageItems, totalPages, toggleSort };

export interface ColumnInfo {
  Name: string;
  DataType: string;
}

/** Check whether a SQL data type name represents a numeric type. */
export function isNumericType(dataType: string): boolean {
  const dt = dataType.toUpperCase();
  return dt === 'INTEGER' || dt === 'REAL' || dt === 'NUMERIC' || dt === 'FLOAT'
    || dt === 'DOUBLE' || dt === 'DECIMAL' || dt === 'INT' || dt === 'BIGINT'
    || dt === 'SMALLINT' || dt === 'TINYINT';
}

/** Format a cell value for display. Null/undefined render as "NULL". */
export function formatCellValue(value: unknown): string {
  if (value === null || value === undefined) return 'NULL';
  return String(value);
}

/** Format an execution time value (number in ms or .NET TimeSpan string). */
export function formatExecutionTime(value: string | number | null): string {
  if (value === null) return '';
  if (typeof value === 'number') {
    if (value >= 1000) return `${(value / 1000).toFixed(2)}s`;
    return `${Math.round(value)}ms`;
  }
  // TimeSpan serialized as "HH:MM:SS.fff" or "00:00:00.0012345"
  const match = value.match(/(\d+):(\d+):(\d+)\.?(\d*)/);
  if (match) {
    const h = parseInt(match[1]);
    const m = parseInt(match[2]);
    const s = parseInt(match[3]);
    const frac = match[4] ? parseInt(match[4].padEnd(7, '0').slice(0, 7)) / 10000 : 0;
    const totalMs = h * 3600000 + m * 60000 + s * 1000 + frac;
    if (totalMs >= 1000) return `${(totalMs / 1000).toFixed(2)}s`;
    return `${Math.round(totalMs)}ms`;
  }
  return value;
}

/** Extract columns from widget data, defaulting to empty array. */
export function extractColumns(data: Record<string, unknown>): ColumnInfo[] {
  return (data.Columns as ColumnInfo[]) ?? [];
}

/** Extract rows from widget data, defaulting to empty array. */
export function extractRows(data: Record<string, unknown>): Record<string, unknown>[] {
  return (data.Rows as Record<string, unknown>[]) ?? [];
}

/** Extract the row count, falling back to the length of the rows array. */
export function extractRowCount(data: Record<string, unknown>): number {
  return (data.RowCount as number) ?? extractRows(data).length;
}
