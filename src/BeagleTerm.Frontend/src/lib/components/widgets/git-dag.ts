/**
 * Pure utility functions for git DAG (commit graph) display logic.
 * Extracted from GitDagWidget.svelte for testability.
 */

/**
 * Lane colors - cycle through distinct hues for visual distinction.
 */
export const LANE_COLORS = [
  '#3b82f6', // blue
  '#22c55e', // green
  '#f59e0b', // amber
  '#ef4444', // red
  '#a855f7', // purple
  '#06b6d4', // cyan
  '#ec4899', // pink
  '#f97316', // orange
  '#14b8a6', // teal
  '#8b5cf6', // violet
] as const;

/**
 * DAG node from backend git log.
 */
export interface DagNode {
  Hash: string;
  ShortHash: string;
  Subject: string;
  Author: string;
  AuthorDate: string;
  Parents: string[];
  Refs: string[];
  Column: number;
}

/**
 * DAG edge connecting parent to child commit.
 */
export interface DagEdge {
  From: string;
  To: string;
}

/**
 * Statistics for a selected commit range.
 */
export interface RangeStats {
  commits: number;
  authors: number;
  authorList: string[];
}

/**
 * Classification of a git reference.
 */
export interface RefClassification {
  type: 'branch' | 'tag' | 'remote';
  label: string;
}

/**
 * Layout constants for DAG rendering.
 */
export const NODE_RADIUS = 5;
export const ROW_HEIGHT = 28;
export const LANE_WIDTH = 20;
export const LEFT_PAD = 16;

/**
 * Get the color for a lane column using modulo cycling.
 */
export function laneColor(column: number): string {
  return LANE_COLORS[column % LANE_COLORS.length];
}

/**
 * Classify a git reference string into branch/tag/remote with label.
 * Handles various ref formats from git log.
 */
export function classifyRef(ref: string): RefClassification {
  if (ref.startsWith('tag: ')) return { type: 'tag', label: ref.slice(5) };
  if (ref.startsWith('refs/tags/')) return { type: 'tag', label: ref.slice(10) };
  if (ref.startsWith('refs/remotes/')) return { type: 'remote', label: ref.slice(13) };
  if (ref.startsWith('refs/heads/')) return { type: 'branch', label: ref.slice(11) };
  if (ref === 'HEAD') return { type: 'branch', label: 'HEAD' };
  return { type: 'branch', label: ref };
}

/**
 * Check if a commit is a merge (has multiple parents).
 */
export function isMergeCommit(node: DagNode): boolean {
  return node.Parents.length > 1;
}

/**
 * Format a date string as relative time or localized date.
 * Returns time for today, days ago for recent, date for older.
 */
export function formatDate(dateStr: string): string {
  const d = new Date(dateStr);
  if (isNaN(d.getTime())) return dateStr;
  const now = new Date();
  const diffMs = now.getTime() - d.getTime();
  const diffDays = Math.floor(diffMs / (1000 * 60 * 60 * 24));

  if (diffDays === 0) {
    return d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
  }
  if (diffDays < 7) {
    return `${diffDays}d ago`;
  }
  if (diffDays < 365) {
    return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
  }
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
}

/**
 * Build a map from commit hash to row index for O(1) lookup.
 */
export function buildNodeRowMap(nodes: DagNode[]): Map<string, number> {
  const map = new Map<string, number>();
  for (let i = 0; i < nodes.length; i++) {
    map.set(nodes[i].Hash, i);
  }
  return map;
}

/**
 * Compute range statistics for a slice of nodes.
 * Returns commit count and unique author information.
 * Returns null if indices are out of bounds or start > end.
 */
export function computeRangeStats(nodes: DagNode[], startIndex: number, endIndex: number): RangeStats | null {
  if (startIndex < 0 || endIndex < 0 || startIndex >= nodes.length || endIndex >= nodes.length || startIndex > endIndex) {
    return null;
  }
  const rangeNodes = nodes.slice(startIndex, endIndex + 1);
  const authors = new Set(rangeNodes.map((n) => n.Author));
  return {
    commits: rangeNodes.length,
    authors: authors.size,
    authorList: [...authors],
  };
}

/**
 * Compute graph width based on max column count.
 */
export function computeGraphWidth(maxColumns: number): number {
  return LEFT_PAD + (maxColumns + 1) * LANE_WIDTH;
}

/**
 * Get the X coordinate for a node in a given column.
 */
export function nodeX(column: number): number {
  return LEFT_PAD + column * LANE_WIDTH;
}

/**
 * Get the Y coordinate for a node at a given row.
 */
export function nodeY(row: number): number {
  return row * ROW_HEIGHT + ROW_HEIGHT / 2;
}

/**
 * Build SVG path data for an edge between two nodes.
 * Returns null if either node row is not found in the map.
 */
export function edgePath(
  edge: DagEdge,
  nodes: DagNode[],
  nodeRowMap: Map<string, number>,
): string | null {
  const fromRow = nodeRowMap.get(edge.From);
  const toRow = nodeRowMap.get(edge.To);
  if (fromRow === undefined || toRow === undefined) return null;

  const fromNode = nodes[fromRow];
  const toNode = nodes[toRow];

  const fromX = nodeX(fromNode.Column);
  const fromY = nodeY(fromRow);
  const toX = nodeX(toNode.Column);
  const toY = nodeY(toRow);

  if (fromX === toX) {
    return `M ${fromX} ${fromY} L ${toX} ${toY}`;
  }

  // Curved path for cross-lane edges using bezier
  const midY = fromY + (toY - fromY) * 0.4;
  return `M ${fromX} ${fromY} C ${fromX} ${midY}, ${toX} ${midY}, ${toX} ${toY}`;
}

/**
 * Compute virtual scroll window indices based on scroll position.
 */
export function computeVirtualScrollWindow(
  scrollTop: number,
  containerHeight: number,
  nodeCount: number,
  overscan: number,
): { startIndex: number; endIndex: number } {
  const startIndex = Math.max(0, Math.floor(scrollTop / ROW_HEIGHT) - overscan);
  const endIndex = Math.min(
    nodeCount,
    Math.ceil((scrollTop + containerHeight) / ROW_HEIGHT) + overscan,
  );
  return { startIndex, endIndex };
}

/**
 * Compute total height for all nodes.
 */
export function totalHeight(nodeCount: number): number {
  return nodeCount * ROW_HEIGHT;
}

/**
 * Compute offset Y for virtual scrolling.
 */
export function offsetIndex(startIndex: number): number {
  return startIndex * ROW_HEIGHT;
}

/**
 * Check if a hash is in the highlighted path set.
 */
export function isInHighlightedPath(hash: string, highlightedHashes: Set<string>): boolean {
  return highlightedHashes.has(hash);
}

/**
 * Check if an index is within the active range.
 */
export function isInRange(
  index: number,
  rangeStart: number,
  rangeEnd: number,
  nodeCount: number,
): boolean {
  if (rangeStart < 0 || rangeEnd < 0) return false;
  const start = Math.min(rangeStart, rangeEnd);
  const end = Math.max(rangeStart, rangeEnd);
  return index >= start && index <= end && index < nodeCount;
}

/**
 * The graph's nodes and edges from a panel's `data` (`Show-GitDag`'s `BeagleGitDag` object).
 *
 * Normalised rather than cast: the template reads `node.Refs.length` and `node.Parents.length`
 * on every row, so one node without them (a payload from a daemon that still flattened nested
 * objects to strings, or a hand-built object) threw inside the render and the whole panel was
 * replaced by the renderer's error. A node with no hash cannot be placed and is dropped.
 */
export function extractDag(data: Record<string, unknown>): { nodes: DagNode[]; edges: DagEdge[]; maxColumns: number } {
  const strings = (v: unknown): string[] =>
    Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : typeof v === 'string' && v ? [v] : [];
  const str = (v: unknown): string => (typeof v === 'string' ? v : '');
  const nodes: DagNode[] = [];
  for (const raw of Array.isArray(data.Nodes) ? data.Nodes : []) {
    if (!raw || typeof raw !== 'object') continue;
    const n = raw as Record<string, unknown>;
    const hash = str(n.Hash);
    if (!hash) continue;
    nodes.push({
      Hash: hash,
      ShortHash: str(n.ShortHash) || hash.slice(0, 7),
      Subject: str(n.Subject),
      Author: str(n.Author),
      AuthorDate: str(n.AuthorDate),
      Parents: strings(n.Parents),
      Refs: strings(n.Refs),
      Column: typeof n.Column === 'number' && n.Column >= 0 ? n.Column : 0,
    });
  }
  const edges: DagEdge[] = [];
  for (const raw of Array.isArray(data.Edges) ? data.Edges : []) {
    if (!raw || typeof raw !== 'object') continue;
    const e = raw as Record<string, unknown>;
    if (typeof e.From === 'string' && typeof e.To === 'string') edges.push({ From: e.From, To: e.To });
  }
  const maxColumns = typeof data.MaxColumns === 'number' && data.MaxColumns > 0 ? data.MaxColumns : 1;
  return { nodes, edges, maxColumns };
}
