import { describe, it, expect } from 'vitest';
import {
  processColumns,
  statusColor,
  getCellValue,
  toggleSort,
  pageItems,
  totalPages,
  sortItems,
} from './process-grid';

describe('processColumns', () => {
  it('has 9 column definitions', () => {
    expect(processColumns).toHaveLength(9);
  });

  it('has Status column with empty label', () => {
    const col = processColumns.find((c) => c.key === 'Status');
    expect(col).toBeDefined();
    expect(col!.label).toBe('');
    expect(col!.numeric).toBe(false);
  });

  it('has numeric PID column', () => {
    const col = processColumns.find((c) => c.key === 'Id');
    expect(col).toBeDefined();
    expect(col!.label).toBe('PID');
    expect(col!.numeric).toBe(true);
  });

  it('has numeric CPU% column', () => {
    const col = processColumns.find((c) => c.key === 'CpuPercent');
    expect(col).toBeDefined();
    expect(col!.label).toBe('CPU%');
    expect(col!.numeric).toBe(true);
  });

  it('has numeric Memory column', () => {
    const col = processColumns.find((c) => c.key === 'MemoryResident');
    expect(col).toBeDefined();
    expect(col!.label).toBe('Memory');
    expect(col!.numeric).toBe(true);
  });

  it('has numeric Threads column', () => {
    const col = processColumns.find((c) => c.key === 'ThreadCount');
    expect(col).toBeDefined();
    expect(col!.label).toBe('Threads');
    expect(col!.numeric).toBe(true);
  });

  it('has numeric Handles column', () => {
    const col = processColumns.find((c) => c.key === 'HandleCount');
    expect(col).toBeDefined();
    expect(col!.label).toBe('Handles');
    expect(col!.numeric).toBe(true);
  });

  it('has non-numeric User column', () => {
    const col = processColumns.find((c) => c.key === 'User');
    expect(col).toBeDefined();
    expect(col!.label).toBe('User');
    expect(col!.numeric).toBe(false);
  });

  it('has non-numeric Uptime column', () => {
    const col = processColumns.find((c) => c.key === 'Uptime');
    expect(col).toBeDefined();
    expect(col!.label).toBe('Uptime');
    expect(col!.numeric).toBe(false);
  });
});

describe('statusColor', () => {
  it('returns green for Running', () => {
    expect(statusColor('Running')).toContain('#22c55e');
  });

  it('returns muted for Sleeping', () => {
    expect(statusColor('Sleeping')).toContain('#6b7280');
  });

  it('returns red for Zombie', () => {
    expect(statusColor('Zombie')).toContain('#ef4444');
  });

  it('returns orange for Stopped', () => {
    expect(statusColor('Stopped')).toContain('#f97316');
  });

  it('returns muted for Idle', () => {
    expect(statusColor('Idle')).toContain('#6b7280');
  });

  it('returns muted for unknown status', () => {
    expect(statusColor('SomethingElse')).toContain('#6b7280');
  });

  it('handles null by returning muted', () => {
    expect(statusColor(null)).toContain('#6b7280');
  });

  it('handles undefined by returning muted', () => {
    expect(statusColor(undefined)).toContain('#6b7280');
  });
});

describe('getCellValue', () => {
  it('formats MemoryResident through formatMemory', () => {
    expect(getCellValue({ MemoryResident: 1048576 }, 'MemoryResident')).toBe('1.0 MB');
  });

  it('returns empty string for CpuPercent', () => {
    expect(getCellValue({ CpuPercent: 45.2 }, 'CpuPercent')).toBe('');
  });

  it('formats Uptime through formatUptime', () => {
    expect(getCellValue({ Uptime: '02:15:30' }, 'Uptime')).toBe('2h 15m');
  });

  it('returns empty string for Status', () => {
    expect(getCellValue({ Status: 'Running' }, 'Status')).toBe('');
  });

  it('returns stringified value for Name', () => {
    expect(getCellValue({ Name: 'node' }, 'Name')).toBe('node');
  });

  it('returns stringified value for Id', () => {
    expect(getCellValue({ Id: 1234 }, 'Id')).toBe('1234');
  });

  it('returns stringified value for ThreadCount', () => {
    expect(getCellValue({ ThreadCount: 8 }, 'ThreadCount')).toBe('8');
  });

  it('returns stringified value for HandleCount', () => {
    expect(getCellValue({ HandleCount: 256 }, 'HandleCount')).toBe('256');
  });

  it('returns stringified value for User', () => {
    expect(getCellValue({ User: 'root' }, 'User')).toBe('root');
  });

  it('returns "-" for null value', () => {
    expect(getCellValue({ User: null }, 'User')).toBe('-');
  });

  it('returns "-" for missing key', () => {
    expect(getCellValue({}, 'User')).toBe('-');
  });

  it('returns "-" for undefined value', () => {
    expect(getCellValue({ User: undefined }, 'User')).toBe('-');
  });
});

describe('toggleSort', () => {
  it('ignores Status column', () => {
    const result = toggleSort('Status', null, 'asc');
    expect(result.sortColumn).toBeNull();
    expect(result.sortDirection).toBe('asc');
  });

  it('preserves existing sort when Status is clicked', () => {
    const result = toggleSort('Status', 'Name', 'desc');
    expect(result.sortColumn).toBe('Name');
    expect(result.sortDirection).toBe('desc');
  });

  it('sets new column to ascending when different column clicked', () => {
    const result = toggleSort('Name', null, 'asc');
    expect(result.sortColumn).toBe('Name');
    expect(result.sortDirection).toBe('asc');
  });

  it('sets ascending when switching from a different column', () => {
    const result = toggleSort('Id', 'Name', 'desc');
    expect(result.sortColumn).toBe('Id');
    expect(result.sortDirection).toBe('asc');
  });

  it('toggles from ascending to descending on same column', () => {
    const result = toggleSort('Name', 'Name', 'asc');
    expect(result.sortColumn).toBe('Name');
    expect(result.sortDirection).toBe('desc');
  });

  it('toggles from descending to ascending on same column', () => {
    const result = toggleSort('Name', 'Name', 'desc');
    expect(result.sortColumn).toBe('Name');
    expect(result.sortDirection).toBe('asc');
  });
});

describe('pageItems', () => {
  it('returns first page of items', () => {
    const items = [1, 2, 3, 4, 5];
    expect(pageItems(items, 0, 3)).toEqual([1, 2, 3]);
  });

  it('returns second page of items', () => {
    const items = [1, 2, 3, 4, 5];
    expect(pageItems(items, 1, 3)).toEqual([4, 5]);
  });

  it('returns empty array for page beyond items', () => {
    const items = [1, 2, 3];
    expect(pageItems(items, 5, 3)).toEqual([]);
  });

  it('returns all items when page size exceeds length', () => {
    const items = [1, 2, 3];
    expect(pageItems(items, 0, 50)).toEqual([1, 2, 3]);
  });

  it('returns empty array for empty input', () => {
    expect(pageItems([], 0, 10)).toEqual([]);
  });
});

describe('totalPages', () => {
  it('returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });

  it('returns 1 when items fit in one page', () => {
    expect(totalPages(10, 50)).toBe(1);
  });

  it('returns 2 when items just exceed one page', () => {
    expect(totalPages(51, 50)).toBe(2);
  });

  it('returns exact number of pages when evenly divisible', () => {
    expect(totalPages(100, 50)).toBe(2);
  });

  it('rounds up for partial last page', () => {
    expect(totalPages(101, 50)).toBe(3);
  });
});

describe('process tree depth rendering', () => {
  it('getCellValue returns Name for processes regardless of TreeDepth', () => {
    expect(getCellValue({ Name: 'child', TreeDepth: 2 }, 'Name')).toBe('child');
  });

  it('TreeDepth does not affect other cell values', () => {
    expect(getCellValue({ Id: 42, TreeDepth: 3 }, 'Id')).toBe('42');
  });
});

describe('empty state', () => {
  it('getCellValue returns "-" for all generic columns on empty process', () => {
    const emptyProcess: Record<string, unknown> = {};
    expect(getCellValue(emptyProcess, 'Name')).toBe('-');
    expect(getCellValue(emptyProcess, 'Id')).toBe('-');
    expect(getCellValue(emptyProcess, 'ThreadCount')).toBe('-');
    expect(getCellValue(emptyProcess, 'HandleCount')).toBe('-');
    expect(getCellValue(emptyProcess, 'User')).toBe('-');
  });

  it('getCellValue returns "0 B" for missing MemoryResident', () => {
    expect(getCellValue({}, 'MemoryResident')).toBe('0 B');
  });

  it('getCellValue returns "-" for missing Uptime', () => {
    expect(getCellValue({}, 'Uptime')).toBe('-');
  });

  it('sortItems handles empty array', () => {
    expect(sortItems([], 'Name', 'asc')).toEqual([]);
  });

  it('pageItems handles empty array', () => {
    expect(pageItems([], 0, 50)).toEqual([]);
  });

  it('totalPages returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });
});

// Blocks that tested re-exports were removed: their own titles said they were
// re-exports, so they were proving another module's function a second time.
// Canonical owners: sortItems / sortIndicator / formatMemory / formatUptime /
// cpuBarWidth in service-grid.test.ts; toggleSort / pageItems / totalPages in
// process-grid.test.ts. Removed here: sortItems, sortIndicator, formatMemory, formatUptime, cpuBarWidth.
