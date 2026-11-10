export type ViewType = 'service' | 'log';

export interface ColumnDef {
  key: string;
  label: string;
  numeric: boolean;
}

export const serviceColumns: ColumnDef[] = [
  { key: 'Status', label: '', numeric: false },
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'StartType', label: 'StartType', numeric: false },
  { key: 'Pid', label: 'PID', numeric: true },
  { key: 'MemoryBytes', label: 'Memory', numeric: true },
  { key: 'CpuPercent', label: 'CPU%', numeric: true },
  { key: 'User', label: 'User', numeric: false },
  { key: 'Uptime', label: 'Uptime', numeric: false },
];

export const logColumns: ColumnDef[] = [
  { key: 'Timestamp', label: 'Timestamp', numeric: false },
  { key: 'Level', label: 'Level', numeric: false },
  { key: 'Message', label: 'Message', numeric: false },
  { key: 'Unit', label: 'Unit', numeric: false },
];

/** Determine whether items represent services or log entries. */
export function detectViewType(items: Record<string, unknown>[]): ViewType {
  if (items.length === 0) return 'service';
  const first = items[0];
  if (first.Level !== undefined && first.Message !== undefined) return 'log';
  return 'service';
}

/** Return the column definitions for a given view type. */
export function columnsForView(vt: ViewType): ColumnDef[] {
  if (vt === 'log') return logColumns;
  return serviceColumns;
}

/** Return the human-readable label for a view type. */
export function viewLabel(vt: ViewType): string {
  if (vt === 'log') return 'log entries';
  return 'services';
}

/** Return a CSS color for a service status. */
export function statusColor(status: unknown): string {
  switch (String(status)) {
    case 'Running': return 'var(--accent-green, #22c55e)';
    case 'Stopped': return 'var(--accent-red, #ef4444)';
    case 'Starting': return 'var(--accent-yellow, #eab308)';
    case 'Stopping': return 'var(--accent-orange, #f97316)';
    case 'Degraded': return 'var(--accent-orange, #f97316)';
    default: return 'var(--fg-muted, #9ca3af)';
  }
}

/** Return a CSS color for a service start type. */
export function startTypeBadgeColor(startType: unknown): string {
  switch (String(startType)) {
    case 'Automatic': return 'var(--accent-blue, #3b82f6)';
    case 'Disabled': return 'var(--accent-red, #ef4444)';
    default: return 'var(--fg-muted, #9ca3af)';
  }
}

/** Return a CSS color for a log level. */
export function logLevelColor(level: unknown): string {
  switch (String(level)) {
    case 'Error': return 'var(--accent-red, #ef4444)';
    case 'Warning': return 'var(--accent-orange, #f97316)';
    case 'Notice': return 'var(--accent-yellow, #eab308)';
    case 'Debug': return 'var(--fg-muted, #9ca3af)';
    default: return 'var(--fg-primary)';
  }
}

/** Format a byte count for display. */
export function formatMemory(bytes: unknown): string {
  const n = Number(bytes);
  if (isNaN(n) || n === 0) return '0 B';
  if (n < 1024) return n + ' B';
  if (n < 1048576) return (n / 1024).toFixed(1) + ' KB';
  if (n < 1073741824) return (n / 1048576).toFixed(1) + ' MB';
  return (n / 1073741824).toFixed(1) + ' GB';
}

/** Format a .NET TimeSpan string for display. */
export function formatUptime(uptime: unknown): string {
  if (!uptime) return '-';
  const s = String(uptime);

  // Parse TimeSpan "d.hh:mm:ss" or "hh:mm:ss" or "hh:mm:ss.fffffff"
  const match = s.match(/(?:(\d+)\.)?(\d+):(\d+):(\d+)/);
  if (!match) return s;

  const days = match[1] ? parseInt(match[1]) : 0;
  const hours = parseInt(match[2]);
  const minutes = parseInt(match[3]);
  const seconds = parseInt(match[4]);

  if (days > 0) return `${days}d ${hours}h`;
  if (hours > 0) return `${hours}h ${minutes}m`;
  if (minutes > 0) return `${minutes}m`;
  return `${seconds}s`;
}

/** Format a timestamp value for display. */
export function formatTimestamp(value: unknown): string {
  if (!value) return '';
  const d = new Date(String(value));
  if (isNaN(d.getTime())) return String(value);
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })
    + ' ' + d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

/** Calculate CPU bar width as a percentage (0-100). */
export function cpuBarWidth(cpuPercent: number): number {
  return Math.min(Math.max(cpuPercent, 0), 100);
}

/** Extract the display value for a service cell. */
export function getServiceCellValue(item: Record<string, unknown>, key: string): string {
  if (key === 'MemoryBytes') return formatMemory(item.MemoryBytes);
  if (key === 'CpuPercent') return '';
  if (key === 'Uptime') return formatUptime(item.Uptime);
  if (key === 'Status') return '';
  if (key === 'StartType') return '';
  if (key === 'Pid') {
    return item.Pid !== null && item.Pid !== undefined ? String(item.Pid) : '-';
  }
  const value = item[key];
  if (value === null || value === undefined) return '-';
  return String(value);
}

/** Extract the display value for a log cell. */
export function getLogCellValue(item: Record<string, unknown>, key: string): string {
  if (key === 'Timestamp') return formatTimestamp(item.Timestamp);
  if (key === 'Level') return '';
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
export function sortItems<T extends object>(
  items: T[],
  sortColumn: string | null,
  sortDirection: 'asc' | 'desc',
): T[] {
  if (!sortColumn) return items;
  const col = sortColumn;
  const dir = sortDirection === 'asc' ? 1 : -1;
  return [...items].sort((a, b) => {
    const va = (a as Record<string, unknown>)[col];
    const vb = (b as Record<string, unknown>)[col];
    if (va === null || va === undefined) return dir;
    if (vb === null || vb === undefined) return -dir;
    if (typeof va === 'number' && typeof vb === 'number') return (va - vb) * dir;
    return String(va).localeCompare(String(vb)) * dir;
  });
}
