import { count, compareNames } from '$lib/utils/formats.svelte';

export type ViewType = 'connection' | 'listener' | 'interface' | 'ping' | 'traceroute' | 'portTest';

export interface ColumnDef {
  key: string;
  label: string;
  numeric: boolean;
}

export const connectionColumns: ColumnDef[] = [
  { key: 'Protocol', label: 'Protocol', numeric: false },
  { key: 'Local', label: 'Local', numeric: false },
  { key: 'Remote', label: 'Remote', numeric: false },
  { key: 'State', label: 'State', numeric: false },
  { key: 'Process', label: 'Process', numeric: false },
];

export const listenerColumns: ColumnDef[] = [
  { key: 'Protocol', label: 'Protocol', numeric: false },
  { key: 'Address', label: 'Address', numeric: false },
  { key: 'Port', label: 'Port', numeric: true },
  { key: 'Process', label: 'Process', numeric: false },
  { key: 'ServiceName', label: 'Service', numeric: false },
];

export const interfaceColumns: ColumnDef[] = [
  { key: 'IsUp', label: '', numeric: false },
  { key: 'Name', label: 'Name', numeric: false },
  { key: 'IPv4Address', label: 'IPv4', numeric: false },
  { key: 'MacAddress', label: 'MAC', numeric: false },
  { key: 'Speed', label: 'Speed', numeric: true },
  { key: 'BytesSent', label: 'TX', numeric: true },
  { key: 'BytesReceived', label: 'RX', numeric: true },
  { key: 'Errors', label: 'Errors', numeric: true },
];

export const pingColumns: ColumnDef[] = [
  { key: 'Sequence', label: 'Seq', numeric: true },
  { key: 'Target', label: 'Target', numeric: false },
  { key: 'RoundtripMs', label: 'RTT', numeric: true },
  { key: 'Ttl', label: 'TTL', numeric: true },
  { key: 'Success', label: 'Status', numeric: false },
];

export const tracerouteColumns: ColumnDef[] = [
  { key: 'HopNumber', label: 'Hop#', numeric: true },
  { key: 'Address', label: 'Address', numeric: false },
  { key: 'Hostname', label: 'Hostname', numeric: false },
  { key: 'RoundtripMs', label: 'RTT', numeric: true },
  { key: 'TimedOut', label: 'Status', numeric: false },
];

export const portTestColumns: ColumnDef[] = [
  { key: 'Host', label: 'Host', numeric: false },
  { key: 'Port', label: 'Port', numeric: true },
  { key: 'IsOpen', label: 'Status', numeric: false },
  { key: 'Protocol', label: 'Protocol', numeric: false },
  { key: 'ServiceName', label: 'Service', numeric: false },
  { key: 'ResponseTimeMs', label: 'Response Time', numeric: true },
];

/** Determine which view to render based on the shape of the first item. */
export function detectViewType(items: Record<string, unknown>[]): ViewType {
  if (items.length === 0) return 'connection';
  const first = items[0];
  if (first.LocalPort !== undefined && first.RemoteAddress !== undefined) return 'connection';
  if (first.ServiceName !== undefined && first.RemoteAddress === undefined) return 'listener';
  if (first.MacAddress !== undefined && first.BytesSent !== undefined) return 'interface';
  if (first.RoundtripMs !== undefined && first.Sequence !== undefined) return 'ping';
  if (first.HopNumber !== undefined) return 'traceroute';
  if (first.IsOpen !== undefined) return 'portTest';
  return 'connection';
}

/** Return the column definitions for a given view type. */
export function columnsForView(vt: ViewType): ColumnDef[] {
  switch (vt) {
    case 'connection': return connectionColumns;
    case 'listener': return listenerColumns;
    case 'interface': return interfaceColumns;
    case 'ping': return pingColumns;
    case 'traceroute': return tracerouteColumns;
    case 'portTest': return portTestColumns;
  }
}

/** Return the human-readable label for a view type. */
export function viewLabel(vt: ViewType): string {
  switch (vt) {
    case 'connection': return 'connections';
    case 'listener': return 'listeners';
    case 'interface': return 'interfaces';
    case 'ping': return 'ping results';
    case 'traceroute': return 'hops';
    case 'portTest': return 'port tests';
  }
}

/** Return a CSS color for a connection state. */
export function stateColor(state: unknown): string {
  switch (String(state)) {
    case 'Established': return 'var(--accent-green, #22c55e)';
    case 'Listen': return 'var(--accent-blue, #3b82f6)';
    case 'TimeWait': return 'var(--fg-muted, #9ca3af)';
    case 'CloseWait': return 'var(--accent-orange, #f97316)';
    case 'SynSent':
    case 'SynReceived': return 'var(--accent-yellow, #eab308)';
    case 'FinWait1':
    case 'FinWait2':
    case 'LastAck':
    case 'Closing':
    case 'Unknown':
    default: return 'var(--fg-muted, #9ca3af)';
  }
}

/** Format a byte count for display. */
export function formatBytes(n: unknown): string {
  const v = Number(n);
  if (isNaN(v) || v === 0) return '0 B';
  if (v < 1024) return v + ' B';
  if (v < 1048576) return count(v / 1024, 1) + ' KB';
  if (v < 1073741824) return count(v / 1048576, 1) + ' MB';
  return count(v / 1073741824, 1) + ' GB';
}

/** Format a speed in bits-per-second for display. */
export function formatSpeed(bitsPerSecond: unknown): string {
  const v = Number(bitsPerSecond);
  if (isNaN(v) || v <= 0) return '-';
  if (v >= 1_000_000_000) return count(v / 1_000_000_000, 0) + ' Gbps';
  return count(v / 1_000_000, 0) + ' Mbps';
}

/** Calculate RTT bar width as a percentage (0-100). */
export function rttBarWidth(rtt: unknown, maxRtt: number): number {
  const v = Number(rtt);
  if (isNaN(v) || v <= 0 || maxRtt <= 0) return 0;
  return Math.min((v / maxRtt) * 100, 100);
}

/** Compute the maximum RTT across all items (for ping/traceroute views). */
export function computeMaxRtt(items: Record<string, unknown>[]): number {
  let max = 0;
  for (const item of items) {
    const rtt = item.RoundtripMs;
    if (typeof rtt === 'number' && rtt > max) max = rtt;
  }
  return max || 1;
}

/** Extract the sortable value for a given column and view type. */
export function getSortValue(
  item: Record<string, unknown>,
  col: string,
  viewType: ViewType,
): unknown {
  if (viewType === 'connection') {
    if (col === 'Local') return (item.LocalPort as number) ?? 0;
    if (col === 'Remote') return (item.RemotePort as number) ?? 0;
    if (col === 'Process') return (item.ProcessName as string) ?? '';
  }
  if (viewType === 'listener' && col === 'Process') {
    return (item.ProcessName as string) ?? '';
  }
  if (viewType === 'interface' && col === 'Errors') {
    return ((item.ErrorsIn as number) ?? 0) + ((item.ErrorsOut as number) ?? 0);
  }
  return item[col];
}

// Identical to service-grid's, so it is re-exported rather than copied. sortItems below is
// NOT re-exported: this grid sorts through getSortValue and handles booleans, which is real
// behaviour of its own.
export { sortIndicator } from '$lib/utils/service-grid';

/** Sort items by a column key, direction, and view type. */
export function sortItems(
  items: Record<string, unknown>[],
  sortColumn: string | null,
  sortDirection: 'asc' | 'desc',
  viewType: ViewType,
): Record<string, unknown>[] {
  if (!sortColumn) return items;
  const col = sortColumn;
  const dir = sortDirection === 'asc' ? 1 : -1;
  return [...items].sort((a, b) => {
    const va = getSortValue(a, col, viewType);
    const vb = getSortValue(b, col, viewType);
    if (va === null || va === undefined) return dir;
    if (vb === null || vb === undefined) return -dir;
    if (typeof va === 'number' && typeof vb === 'number') return (va - vb) * dir;
    if (typeof va === 'boolean' && typeof vb === 'boolean') return (Number(va) - Number(vb)) * dir;
    return compareNames(String(va), String(vb)) * dir;
  });
}
