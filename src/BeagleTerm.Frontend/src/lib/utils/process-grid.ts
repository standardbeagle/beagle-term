import { formatMemory, formatUptime, cpuBarWidth, sortItems, sortIndicator } from './service-grid';

export { formatMemory, formatUptime, cpuBarWidth, sortItems, sortIndicator };

export interface ColumnDef {
  key: string;
  label: string;
  numeric: boolean;
}

export const processColumns: ColumnDef[] = [
  { key: 'Status', label: '', numeric: false },
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'Id', label: 'PID', numeric: true },
  { key: 'CpuPercent', label: 'CPU%', numeric: true },
  { key: 'MemoryResident', label: 'Memory', numeric: true },
  { key: 'ThreadCount', label: 'Threads', numeric: true },
  { key: 'HandleCount', label: 'Handles', numeric: true },
  { key: 'User', label: 'User', numeric: false },
  { key: 'Uptime', label: 'Uptime', numeric: false },
];

/** Return a CSS color for a process status. */
export function statusColor(status: unknown): string {
  switch (String(status)) {
    case 'Running': return 'var(--accent-green, #22c55e)';
    case 'Sleeping': return 'var(--fg-muted, #6b7280)';
    case 'Zombie': return 'var(--accent-red, #ef4444)';
    case 'Stopped': return 'var(--accent-orange, #f97316)';
    case 'Idle': return 'var(--fg-muted, #6b7280)';
    default: return 'var(--fg-muted, #6b7280)';
  }
}

/** Extract the display value for a process cell. */
export function getCellValue(item: Record<string, unknown>, key: string): string {
  if (key === 'MemoryResident') return formatMemory(item.MemoryResident);
  if (key === 'CpuPercent') return '';
  if (key === 'Uptime') return formatUptime(item.Uptime);
  if (key === 'Status') return '';
  const value = item[key];
  if (value === null || value === undefined) return '-';
  return String(value);
}

/** Compute the next sort state after toggling a column header. */
export function toggleSort(
  colKey: string,
  currentColumn: string | null,
  currentDirection: 'asc' | 'desc',
): { sortColumn: string | null; sortDirection: 'asc' | 'desc' } {
  if (colKey === 'Status') return { sortColumn: currentColumn, sortDirection: currentDirection };
  if (currentColumn === colKey) {
    return { sortColumn: colKey, sortDirection: currentDirection === 'asc' ? 'desc' : 'asc' };
  }
  return { sortColumn: colKey, sortDirection: 'asc' };
}

/** Slice a sorted item list into a page. */
export function pageItems<T>(items: T[], currentPage: number, pageSize: number): T[] {
  return items.slice(currentPage * pageSize, (currentPage + 1) * pageSize);
}

/** Calculate total number of pages for a given item count and page size. */
export function totalPages(itemCount: number, pageSize: number): number {
  return Math.max(1, Math.ceil(itemCount / pageSize));
}
