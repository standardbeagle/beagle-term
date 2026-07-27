import { describe, it, expect } from 'vitest';
import {
  LANE_COLORS,
  laneColor,
  classifyRef,
  isMergeCommit,
  formatDate,
  buildNodeRowMap,
  computeRangeStats,
  computeGraphWidth,
  nodeX,
  nodeY,
  edgePath,
  computeVirtualScrollWindow,
  totalHeight,
  offsetIndex,
  isInHighlightedPath,
  isInRange,
  NODE_RADIUS,
  ROW_HEIGHT,
  LANE_WIDTH,
  LEFT_PAD,
  type DagNode,
  type DagEdge,
  type RefClassification,
} from './git-dag';

describe('constants', () => {
  it('has 10 lane colors', () => {
    expect(LANE_COLORS).toHaveLength(10);
  });

  it('has correct layout constants', () => {
    expect(NODE_RADIUS).toBe(5);
    expect(ROW_HEIGHT).toBe(28);
    expect(LANE_WIDTH).toBe(20);
    expect(LEFT_PAD).toBe(16);
  });
});

describe('laneColor', () => {
  it('returns first color for column 0', () => {
    expect(laneColor(0)).toBe(LANE_COLORS[0]);
  });

  it('returns second color for column 1', () => {
    expect(laneColor(1)).toBe(LANE_COLORS[1]);
  });

  it('cycles back to first color after exhausting palette', () => {
    expect(laneColor(10)).toBe(LANE_COLORS[0]);
    expect(laneColor(11)).toBe(LANE_COLORS[1]);
    expect(laneColor(20)).toBe(LANE_COLORS[0]);
  });
});

describe('classifyRef', () => {
  it('classifies tag: prefix as tag', () => {
    const result = classifyRef('tag: v1.0.0');
    expect(result).toEqual<RefClassification>({ type: 'tag', label: 'v1.0.0' });
  });

  it('classifies refs/tags/ as tag', () => {
    const result = classifyRef('refs/tags/v2.0.0');
    expect(result).toEqual<RefClassification>({ type: 'tag', label: 'v2.0.0' });
  });

  it('classifies refs/remotes/ as remote', () => {
    const result = classifyRef('refs/remotes/origin/main');
    expect(result).toEqual<RefClassification>({ type: 'remote', label: 'origin/main' });
  });

  it('classifies refs/heads/ as branch', () => {
    const result = classifyRef('refs/heads/feature');
    expect(result).toEqual<RefClassification>({ type: 'branch', label: 'feature' });
  });

  it('classifies HEAD as branch', () => {
    const result = classifyRef('HEAD');
    expect(result).toEqual<RefClassification>({ type: 'branch', label: 'HEAD' });
  });

  it('classifies plain branch name as branch', () => {
    const result = classifyRef('main');
    expect(result).toEqual<RefClassification>({ type: 'branch', label: 'main' });
  });

  it('handles refs with nested paths', () => {
    const result = classifyRef('refs/remotes/origin/feature/branch');
    expect(result.type).toBe('remote');
    expect(result.label).toBe('origin/feature/branch');
  });
});

describe('isMergeCommit', () => {
  const createNode = (parents: string[]): DagNode => ({
    Hash: 'abc123',
    ShortHash: 'abc123',
    Subject: 'Test',
    Author: 'Test',
    AuthorDate: '2024-01-01T00:00:00Z',
    Parents: parents,
    Refs: [],
    Column: 0,
  });

  it('returns false for commit with no parents (root commit)', () => {
    expect(isMergeCommit(createNode([]))).toBe(false);
  });

  it('returns false for commit with single parent', () => {
    expect(isMergeCommit(createNode(['def456']))).toBe(false);
  });

  it('returns true for merge commit with two parents', () => {
    expect(isMergeCommit(createNode(['parent1', 'parent2']))).toBe(true);
  });

  it('returns true for octopus merge with many parents', () => {
    expect(isMergeCommit(createNode(['p1', 'p2', 'p3', 'p4']))).toBe(true);
  });
});

describe('formatDate', () => {
  it('returns time for today', () => {
    const now = new Date();
    const result = formatDate(now.toISOString());
    // toLocaleTimeString varies by locale - just verify it's not the original string
    expect(result).toBeTruthy();
    expect(result).not.toBe(now.toISOString());
  });

  it('returnsXd ago for recent days', () => {
    const yesterday = new Date(Date.now() - 24 * 60 * 60 * 1000);
    expect(formatDate(yesterday.toISOString())).toBe('1d ago');

    const threeDaysAgo = new Date(Date.now() - 3 * 24 * 60 * 60 * 1000);
    expect(formatDate(threeDaysAgo.toISOString())).toBe('3d ago');
  });

  it('returns localized date for less than a year', () => {
    const twoMonthsAgo = new Date(Date.now() - 60 * 24 * 60 * 60 * 1000);
    const result = formatDate(twoMonthsAgo.toISOString());
    expect(result).toMatch(/^[A-Z][a-z]{2}\s+\d{1,2}$/); // "MMM D"
  });

  it('returns full date for older than a year', () => {
    const oldDate = new Date('2020-01-15T10:00:00Z');
    const result = formatDate(oldDate.toISOString());
    expect(result).toMatch(/2020/); // Contains year
    expect(result).toMatch(/Jan/); // Contains month
  });

  it('returns original string for invalid date', () => {
    expect(formatDate('invalid-date')).toBe('invalid-date');
    expect(formatDate('')).toBe('');
    expect(formatDate('not-a-date')).toBe('not-a-date');
  });
});

describe('buildNodeRowMap', () => {
  const nodes: DagNode[] = [
    { Hash: 'a', ShortHash: 'a', Subject: 'A', Author: 'A', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: [], Column: 0 },
    { Hash: 'b', ShortHash: 'b', Subject: 'B', Author: 'B', AuthorDate: '2024-01-02T00:00:00Z', Parents: [], Refs: [], Column: 1 },
    { Hash: 'c', ShortHash: 'c', Subject: 'C', Author: 'C', AuthorDate: '2024-01-03T00:00:00Z', Parents: [], Refs: [], Column: 0 },
  ];

  it('builds correct hash to row index mapping', () => {
    const map = buildNodeRowMap(nodes);
    expect(map.get('a')).toBe(0);
    expect(map.get('b')).toBe(1);
    expect(map.get('c')).toBe(2);
  });

  it('returns empty map for empty nodes', () => {
    const map = buildNodeRowMap([]);
    expect(map.size).toBe(0);
  });

  it('handles duplicate hashes (later overwrites)', () => {
    const dupes: DagNode[] = [
      { Hash: 'a', ShortHash: 'a', Subject: 'A', Author: 'A', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: [], Column: 0 },
      { Hash: 'a', ShortHash: 'a', Subject: 'A2', Author: 'A', AuthorDate: '2024-01-02T00:00:00Z', Parents: [], Refs: [], Column: 1 },
    ];
    const map = buildNodeRowMap(dupes);
    expect(map.get('a')).toBe(1); // Last index wins
  });
});

describe('computeRangeStats', () => {
  const nodes: DagNode[] = [
    { Hash: 'a', ShortHash: 'a', Subject: 'A', Author: 'Alice', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: [], Column: 0 },
    { Hash: 'b', ShortHash: 'b', Subject: 'B', Author: 'Bob', AuthorDate: '2024-01-02T00:00:00Z', Parents: [], Refs: [], Column: 1 },
    { Hash: 'c', ShortHash: 'c', Subject: 'C', Author: 'Alice', AuthorDate: '2024-01-03T00:00:00Z', Parents: [], Refs: [], Column: 0 },
    { Hash: 'd', ShortHash: 'd', Subject: 'D', Author: 'Charlie', AuthorDate: '2024-01-04T00:00:00Z', Parents: [], Refs: [], Column: 1 },
  ];

  it('computes stats for valid range', () => {
    const stats = computeRangeStats(nodes, 0, 2);
    expect(stats).toEqual({
      commits: 3,
      authors: 2,
      authorList: ['Alice', 'Bob'],
    });
  });

  it('handles single node range', () => {
    const stats = computeRangeStats(nodes, 1, 1);
    expect(stats).toEqual({
      commits: 1,
      authors: 1,
      authorList: ['Bob'],
    });
  });

  it('returns null for reversed start/end indices (negative slice)', () => {
    // computeRangeStats expects start <= end; reversed returns null
    const stats = computeRangeStats(nodes, 2, 0);
    expect(stats).toBeNull();
  });

  it('handles correct range when start > end with normalized values', () => {
    // The widget normalizes indices before calling computeRangeStats
    const start = 0;
    const end = 2;
    const stats = computeRangeStats(nodes, start, end);
    expect(stats).toEqual({
      commits: 3,
      authors: 2,
      authorList: ['Alice', 'Bob'],
    });
  });

  it('returns null for out of bounds start', () => {
    expect(computeRangeStats(nodes, -1, 2)).toBeNull();
    expect(computeRangeStats(nodes, 10, 12)).toBeNull();
  });

  it('returns null for out of bounds end', () => {
    expect(computeRangeStats(nodes, 0, 10)).toBeNull();
  });

  it('returns null for empty nodes', () => {
    expect(computeRangeStats([], 0, 0)).toBeNull();
  });

  it('counts unique authors correctly', () => {
    const stats = computeRangeStats(nodes, 0, 3);
    expect(stats?.authors).toBe(3);
    expect(stats?.authorList).toContain('Alice');
    expect(stats?.authorList).toContain('Bob');
    expect(stats?.authorList).toContain('Charlie');
  });
});

describe('computeGraphWidth', () => {
  it('computes width for single column', () => {
    expect(computeGraphWidth(1)).toBe(16 + (1 + 1) * 20); // 56
  });

  it('computes width for multiple columns', () => {
    expect(computeGraphWidth(5)).toBe(16 + (5 + 1) * 20); // 136
  });

  it('handles zero columns', () => {
    expect(computeGraphWidth(0)).toBe(16 + (0 + 1) * 20); // 36
  });
});

describe('nodeX', () => {
  it('computes X position for column 0', () => {
    expect(nodeX(0)).toBe(LEFT_PAD);
  });

  it('computes X position for column 1', () => {
    expect(nodeX(1)).toBe(LEFT_PAD + LANE_WIDTH);
  });

  it('computes X position for higher columns', () => {
    expect(nodeX(5)).toBe(LEFT_PAD + 5 * LANE_WIDTH);
  });
});

describe('nodeY', () => {
  it('computes Y position for row 0', () => {
    expect(nodeY(0)).toBe(ROW_HEIGHT / 2);
  });

  it('computes Y position for row 1', () => {
    expect(nodeY(1)).toBe(ROW_HEIGHT + ROW_HEIGHT / 2);
  });

  it('computes Y position for higher rows', () => {
    expect(nodeY(10)).toBe(10 * ROW_HEIGHT + ROW_HEIGHT / 2);
  });
});

describe('edgePath', () => {
  const nodes: DagNode[] = [
    { Hash: 'a', ShortHash: 'a', Subject: 'A', Author: 'A', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: [], Column: 0 },
    { Hash: 'b', ShortHash: 'b', Subject: 'B', Author: 'B', AuthorDate: '2024-01-02T00:00:00Z', Parents: ['a'], Refs: [], Column: 1 },
    { Hash: 'c', ShortHash: 'c', Subject: 'C', Author: 'C', AuthorDate: '2024-01-03T00:00:00Z', Parents: [], Refs: [], Column: 0 },
  ];

  it('returns null for missing from node', () => {
    const map = buildNodeRowMap(nodes);
    const edge: DagEdge = { From: 'missing', To: 'a' };
    expect(edgePath(edge, nodes, map)).toBeNull();
  });

  it('returns null for missing to node', () => {
    const map = buildNodeRowMap(nodes);
    const edge: DagEdge = { From: 'a', To: 'missing' };
    expect(edgePath(edge, nodes, map)).toBeNull();
  });

  it('returns straight line path for same column', () => {
    const map = buildNodeRowMap(nodes);
    const edge: DagEdge = { From: 'a', To: 'c' };
    const path = edgePath(edge, nodes, map);
    expect(path).toMatch(/^M \d+ \d+ L \d+ \d+$/);
  });

  it('returns curved path for cross-lane edges', () => {
    const map = buildNodeRowMap(nodes);
    const edge: DagEdge = { From: 'a', To: 'b' };
    const path = edgePath(edge, nodes, map);
    expect(path).toMatch(/^M \d+ \d+ C/); // Uses bezier curve
  });
});

describe('computeVirtualScrollWindow', () => {
  it('computes window at top of list', () => {
    const result = computeVirtualScrollWindow(0, 400, 100, 10);
    expect(result.startIndex).toBe(0);
    expect(result.endIndex).toBe(25); // Math.ceil(400 / 28) + 10 = 15 + 10 = 25
  });

  it('computes window in middle of list', () => {
    const result = computeVirtualScrollWindow(560, 400, 100, 10); // scrolled to row 20
    expect(result.startIndex).toBe(10); // 560/28 - 10 = 20 - 10 = 10
    expect(result.endIndex).toBe(45); // Math.ceil((560+400)/28) + 10 = 35 + 10 = 45
  });

  it('handles overscan correctly', () => {
    const result = computeVirtualScrollWindow(1000, 400, 100, 5);
    expect(result.startIndex).toBe(30); // Math.floor(1000/28) - 5 = 35 - 5 = 30
  });

  it('clamps end index to node count', () => {
    const result = computeVirtualScrollWindow(0, 400, 20, 10);
    expect(result.endIndex).toBe(20);
  });

  it('handles small node count', () => {
    const result = computeVirtualScrollWindow(0, 400, 5, 10);
    expect(result.startIndex).toBe(0);
    expect(result.endIndex).toBe(5);
  });

  it('handles empty nodes', () => {
    const result = computeVirtualScrollWindow(0, 400, 0, 10);
    expect(result.startIndex).toBe(0);
    expect(result.endIndex).toBe(0);
  });
});

describe('totalHeight', () => {
  it('computes height for node count', () => {
    expect(totalHeight(10)).toBe(280);
    expect(totalHeight(100)).toBe(2800);
  });

  it('returns 0 for empty nodes', () => {
    expect(totalHeight(0)).toBe(0);
  });
});

describe('offsetIndex', () => {
  it('computes offset Y for start index', () => {
    expect(offsetIndex(0)).toBe(0);
    expect(offsetIndex(1)).toBe(28);
    expect(offsetIndex(10)).toBe(280);
  });
});

describe('isInHighlightedPath', () => {
  it('returns true when hash is in set', () => {
    const set = new Set(['a', 'b', 'c']);
    expect(isInHighlightedPath('a', set)).toBe(true);
    expect(isInHighlightedPath('b', set)).toBe(true);
  });

  it('returns false when hash is not in set', () => {
    const set = new Set(['a', 'b', 'c']);
    expect(isInHighlightedPath('d', set)).toBe(false);
  });

  it('returns false for empty set', () => {
    const set = new Set<string>();
    expect(isInHighlightedPath('a', set)).toBe(false);
  });
});

describe('isInRange', () => {
  it('returns true for index within range', () => {
    expect(isInRange(5, 0, 10, 20)).toBe(true);
    expect(isInRange(0, 0, 10, 20)).toBe(true);
    expect(isInRange(10, 0, 10, 20)).toBe(true);
  });

  it('returns true for reversed range', () => {
    expect(isInRange(5, 10, 0, 20)).toBe(true);
  });

  it('returns false for index outside range', () => {
    expect(isInRange(11, 0, 10, 20)).toBe(false);
    expect(isInRange(-1, 0, 10, 20)).toBe(false);
  });

  it('returns false for out of bounds index', () => {
    expect(isInRange(15, 0, 10, 10)).toBe(false); // index >= nodeCount
  });

  it('returns false when range not active (negative start)', () => {
    expect(isInRange(5, -1, 10, 20)).toBe(false);
  });

  it('returns false when range not active (negative end)', () => {
    expect(isInRange(5, 0, -1, 20)).toBe(false);
  });
});

describe('integration scenarios', () => {
  it('computes full virtual scroll state', () => {
    const nodeCount = 100;
    const scrollTop = 560;
    const containerHeight = 400;
    const overscan = 10;

    const window = computeVirtualScrollWindow(scrollTop, containerHeight, nodeCount, overscan);
    const height = totalHeight(nodeCount);
    const offset = offsetIndex(window.startIndex);

    expect(window.startIndex).toBeGreaterThanOrEqual(0);
    expect(window.endIndex).toBeLessThanOrEqual(nodeCount);
    expect(height).toBe(2800);
    expect(offset).toBe(window.startIndex * ROW_HEIGHT);
  });

  it('handles empty DAG history', () => {
    const nodes: DagNode[] = [];
    const map = buildNodeRowMap(nodes);
    expect(map.size).toBe(0);
    expect(totalHeight(0)).toBe(0);
    expect(computeRangeStats(nodes, 0, 0)).toBeNull();
  });

  it('handles single commit DAG', () => {
    const nodes: DagNode[] = [
      { Hash: 'a', ShortHash: 'a', Subject: 'Initial', Author: 'A', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: ['HEAD'], Column: 0 },
    ];
    const map = buildNodeRowMap(nodes);
    expect(map.get('a')).toBe(0);
    expect(computeRangeStats(nodes, 0, 0)).toEqual({
      commits: 1,
      authors: 1,
      authorList: ['A'],
    });
  });

  it('handles merge scenario', () => {
    const nodes: DagNode[] = [
      { Hash: 'a', ShortHash: 'a', Subject: 'Base', Author: 'A', AuthorDate: '2024-01-01T00:00:00Z', Parents: [], Refs: [], Column: 0 },
      { Hash: 'b', ShortHash: 'b', Subject: 'Feature', Author: 'B', AuthorDate: '2024-01-02T00:00:00Z', Parents: ['a'], Refs: [], Column: 1 },
      { Hash: 'c', ShortHash: 'c', Subject: 'Merge', Author: 'C', AuthorDate: '2024-01-03T00:00:00Z', Parents: ['a', 'b'], Refs: ['HEAD'], Column: 0 },
    ];

    expect(isMergeCommit(nodes[0])).toBe(false);
    expect(isMergeCommit(nodes[1])).toBe(false);
    expect(isMergeCommit(nodes[2])).toBe(true);

    const map = buildNodeRowMap(nodes);
    const edge1: DagEdge = { From: 'a', To: 'c' };
    const edge2: DagEdge = { From: 'b', To: 'c' };
    expect(edgePath(edge1, nodes, map)).toBeTruthy();
    expect(edgePath(edge2, nodes, map)).toBeTruthy();
  });

  it('classifies various ref types in real scenario', () => {
    const refs = [
      'HEAD',
      'main',
      'refs/heads/feature',
      'tag: v1.0.0',
      'refs/tags/v2.0.0',
      'refs/remotes/origin/main',
    ];

    const classifications = refs.map(classifyRef);
    expect(classifications[0]).toEqual({ type: 'branch', label: 'HEAD' });
    expect(classifications[1]).toEqual({ type: 'branch', label: 'main' });
    expect(classifications[2]).toEqual({ type: 'branch', label: 'feature' });
    expect(classifications[3]).toEqual({ type: 'tag', label: 'v1.0.0' });
    expect(classifications[4]).toEqual({ type: 'tag', label: 'v2.0.0' });
    expect(classifications[5]).toEqual({ type: 'remote', label: 'origin/main' });
  });
});
