export interface ConnectionEntry {
  kind: string;
  name: string;
  uri?: string;
}

/** Maps a connection kind to its short display label. */
export function kindIcon(kind: string): string {
  switch (kind) {
    case 'local': return '~';
    case 'wsl': return 'WSL';
    case 'ssh': return 'SSH';
    case 'workspace': return 'WS';
    case 'docker': return 'DKR';
    default: return kind;
  }
}

/** Filters connections by matching filter text against name, kind, and URI (case-insensitive). */
export function filterConnections(
  connections: ConnectionEntry[],
  filter: string,
): ConnectionEntry[] {
  const trimmed = filter.trim();
  if (!trimmed) return connections;

  const lower = trimmed.toLowerCase();
  return connections.filter((c) =>
    c.name.toLowerCase().includes(lower) ||
    (c.uri?.toLowerCase().includes(lower) ?? false) ||
    c.kind.toLowerCase().includes(lower)
  );
}
