import { describe, it, expect } from 'vitest';
import {
  fileColumns,
  searchColumns,
  diskUsageColumns,
  detectViewType,
  columnsForView,
  viewLabel,
  formatModified,
  getCellValue,
  sortItems,
  sortIndicator,
  pageItems,
  totalPages,
  toggleSort,
} from './file-grid';

describe('column definitions', () => {
  it('fileColumns has 5 columns', () => {
    expect(fileColumns).toHaveLength(5);
  });

  it('fileColumns has Name, SizeHuman, Modified, Extension, Permissions keys', () => {
    const keys = fileColumns.map((c) => c.key);
    expect(keys).toEqual(['Name', 'SizeHuman', 'Modified', 'Extension', 'Permissions']);
  });

  it('fileColumns has numeric SizeHuman column', () => {
    const col = fileColumns.find((c) => c.key === 'SizeHuman');
    expect(col).toBeDefined();
    expect(col!.numeric).toBe(true);
    expect(col!.mono).toBe(true);
  });

  it('fileColumns has mono Permissions column', () => {
    const col = fileColumns.find((c) => c.key === 'Permissions');
    expect(col).toBeDefined();
    expect(col!.mono).toBe(true);
  });

  it('searchColumns has 6 columns including MatchLineNumber and MatchLine', () => {
    expect(searchColumns).toHaveLength(6);
    const keys = searchColumns.map((c) => c.key);
    expect(keys).toContain('MatchLineNumber');
    expect(keys).toContain('MatchLine');
  });

  it('searchColumns MatchLineNumber is numeric', () => {
    const col = searchColumns.find((c) => c.key === 'MatchLineNumber');
    expect(col!.numeric).toBe(true);
    expect(col!.mono).toBe(true);
  });

  it('searchColumns MatchLine is mono but not numeric', () => {
    const col = searchColumns.find((c) => c.key === 'MatchLine');
    expect(col!.numeric).toBe(false);
    expect(col!.mono).toBe(true);
  });

  it('diskUsageColumns has 4 columns including FileCount and DirectoryCount', () => {
    expect(diskUsageColumns).toHaveLength(4);
    const keys = diskUsageColumns.map((c) => c.key);
    expect(keys).toContain('FileCount');
    expect(keys).toContain('DirectoryCount');
  });

  it('diskUsageColumns FileCount and DirectoryCount are numeric', () => {
    const files = diskUsageColumns.find((c) => c.key === 'FileCount');
    const dirs = diskUsageColumns.find((c) => c.key === 'DirectoryCount');
    expect(files!.numeric).toBe(true);
    expect(dirs!.numeric).toBe(true);
  });
});

describe('detectViewType', () => {
  it('returns files for empty array', () => {
    expect(detectViewType([])).toBe('files');
  });

  it('returns files for plain file entries', () => {
    const items = [{ Name: 'test.txt', Size: 100 }];
    expect(detectViewType(items)).toBe('files');
  });

  it('returns search when MatchLine is present', () => {
    const items = [{ Name: 'test.txt', MatchLine: 'hello world' }];
    expect(detectViewType(items)).toBe('search');
  });

  it('returns search when MatchLineNumber is present', () => {
    const items = [{ Name: 'test.txt', MatchLineNumber: 42 }];
    expect(detectViewType(items)).toBe('search');
  });

  it('returns search when both MatchLine and MatchLineNumber are present', () => {
    const items = [{ Name: 'test.txt', MatchLine: 'hello', MatchLineNumber: 10 }];
    expect(detectViewType(items)).toBe('search');
  });

  it('returns diskUsage when FileCount is present', () => {
    const items = [{ Name: 'src', FileCount: 42 }];
    expect(detectViewType(items)).toBe('diskUsage');
  });

  it('returns diskUsage when DirectoryCount is present', () => {
    const items = [{ Name: 'src', DirectoryCount: 5 }];
    expect(detectViewType(items)).toBe('diskUsage');
  });

  it('returns diskUsage when both FileCount and DirectoryCount are present', () => {
    const items = [{ Name: 'src', FileCount: 10, DirectoryCount: 3 }];
    expect(detectViewType(items)).toBe('diskUsage');
  });

  it('prefers search over diskUsage when both markers present', () => {
    const items = [{ Name: 'test.txt', MatchLine: 'found', FileCount: 1 }];
    expect(detectViewType(items)).toBe('search');
  });

  it('returns files for entries with IsDirectory but no search/disk markers', () => {
    const items = [{ Name: 'docs', IsDirectory: true, Size: 0 }];
    expect(detectViewType(items)).toBe('files');
  });

  it('returns files for entries with IsHidden but no search/disk markers', () => {
    const items = [{ Name: '.gitignore', IsHidden: true }];
    expect(detectViewType(items)).toBe('files');
  });
});

describe('columnsForView', () => {
  it('returns fileColumns for files view', () => {
    expect(columnsForView('files')).toBe(fileColumns);
  });

  it('returns searchColumns for search view', () => {
    expect(columnsForView('search')).toBe(searchColumns);
  });

  it('returns diskUsageColumns for diskUsage view', () => {
    expect(columnsForView('diskUsage')).toBe(diskUsageColumns);
  });
});

describe('viewLabel', () => {
  it('returns "items" for files view', () => {
    expect(viewLabel('files')).toBe('items');
  });

  it('returns "items" for search view', () => {
    expect(viewLabel('search')).toBe('items');
  });

  it('returns "entries" for diskUsage view', () => {
    expect(viewLabel('diskUsage')).toBe('entries');
  });
});

describe('formatModified', () => {
  it('returns empty string for null', () => {
    expect(formatModified(null)).toBe('');
  });

  it('returns empty string for undefined', () => {
    expect(formatModified(undefined)).toBe('');
  });

  it('returns empty string for empty string', () => {
    expect(formatModified('')).toBe('');
  });

  it('returns raw string for invalid date', () => {
    expect(formatModified('not-a-date')).toBe('not-a-date');
  });

  it('formats a valid ISO date string', () => {
    const result = formatModified('2024-06-15T10:30:00Z');
    expect(result).toBeTruthy();
    expect(result.length).toBeGreaterThan(0);
    // The exact format depends on locale, but it should contain year and time parts
    expect(result).toContain('2024');
  });

  it('formats another valid ISO date string', () => {
    const result = formatModified('2023-06-15T12:00:00Z');
    expect(result).toContain('2023');
  });
});

describe('getCellValue', () => {
  it('returns Name as string', () => {
    expect(getCellValue({ Name: 'test.txt' }, 'Name')).toBe('test.txt');
  });

  it('returns SizeHuman as string', () => {
    expect(getCellValue({ SizeHuman: '1.5 KB' }, 'SizeHuman')).toBe('1.5 KB');
  });

  it('returns Extension as string', () => {
    expect(getCellValue({ Extension: '.ts' }, 'Extension')).toBe('.ts');
  });

  it('returns Permissions as string', () => {
    expect(getCellValue({ Permissions: 'rwxr-xr-x' }, 'Permissions')).toBe('rwxr-xr-x');
  });

  it('returns empty string for null value', () => {
    expect(getCellValue({ Extension: null }, 'Extension')).toBe('');
  });

  it('returns empty string for undefined value', () => {
    expect(getCellValue({ Extension: undefined }, 'Extension')).toBe('');
  });

  it('returns empty string for missing key', () => {
    expect(getCellValue({}, 'Permissions')).toBe('');
  });

  it('formats Modified through formatModified', () => {
    const result = getCellValue({ Modified: '2024-06-15T10:30:00Z' }, 'Modified');
    expect(result).toContain('2024');
  });

  it('returns empty string for null Modified', () => {
    expect(getCellValue({ Modified: null }, 'Modified')).toBe('');
  });

  it('returns MatchLine as string', () => {
    expect(getCellValue({ MatchLine: 'const x = 1;' }, 'MatchLine')).toBe('const x = 1;');
  });

  it('returns MatchLineNumber as string', () => {
    expect(getCellValue({ MatchLineNumber: 42 }, 'MatchLineNumber')).toBe('42');
  });

  it('returns FileCount as string', () => {
    expect(getCellValue({ FileCount: 100 }, 'FileCount')).toBe('100');
  });

  it('returns DirectoryCount as string', () => {
    expect(getCellValue({ DirectoryCount: 5 }, 'DirectoryCount')).toBe('5');
  });

  it('returns boolean IsDirectory as string', () => {
    expect(getCellValue({ IsDirectory: true }, 'IsDirectory')).toBe('true');
  });

  it('returns boolean IsHidden as string', () => {
    expect(getCellValue({ IsHidden: true }, 'IsHidden')).toBe('true');
  });
});

describe('file and directory listing', () => {
  const fileEntry = {
    Name: 'readme.md',
    SizeHuman: '2.3 KB',
    Modified: '2024-03-10T14:20:00Z',
    Extension: '.md',
    IsDirectory: false,
    IsHidden: false,
    Permissions: 'rw-r--r--',
  };

  const dirEntry = {
    Name: 'src',
    SizeHuman: '4.0 KB',
    Modified: '2024-03-10T14:20:00Z',
    Extension: null,
    IsDirectory: true,
    IsHidden: false,
    Permissions: 'rwxr-xr-x',
  };

  it('detects file listing view type', () => {
    expect(detectViewType([fileEntry, dirEntry])).toBe('files');
  });

  it('getCellValue returns file name', () => {
    expect(getCellValue(fileEntry, 'Name')).toBe('readme.md');
  });

  it('getCellValue returns directory name', () => {
    expect(getCellValue(dirEntry, 'Name')).toBe('src');
  });

  it('getCellValue returns size for file', () => {
    expect(getCellValue(fileEntry, 'SizeHuman')).toBe('2.3 KB');
  });

  it('getCellValue returns size for directory', () => {
    expect(getCellValue(dirEntry, 'SizeHuman')).toBe('4.0 KB');
  });

  it('getCellValue returns extension for file', () => {
    expect(getCellValue(fileEntry, 'Extension')).toBe('.md');
  });

  it('getCellValue returns empty string for directory extension', () => {
    expect(getCellValue(dirEntry, 'Extension')).toBe('');
  });

  it('getCellValue returns permissions for file', () => {
    expect(getCellValue(fileEntry, 'Permissions')).toBe('rw-r--r--');
  });

  it('getCellValue returns permissions for directory', () => {
    expect(getCellValue(dirEntry, 'Permissions')).toBe('rwxr-xr-x');
  });
});

describe('hidden files', () => {
  const hiddenFile = {
    Name: '.gitignore',
    SizeHuman: '128 B',
    Modified: '2024-01-01T00:00:00Z',
    Extension: null,
    IsDirectory: false,
    IsHidden: true,
    Permissions: 'rw-r--r--',
  };

  const hiddenDir = {
    Name: '.config',
    SizeHuman: '4.0 KB',
    Modified: '2024-01-01T00:00:00Z',
    Extension: null,
    IsDirectory: true,
    IsHidden: true,
    Permissions: 'rwxr-xr-x',
  };

  it('detects hidden files as files view', () => {
    expect(detectViewType([hiddenFile, hiddenDir])).toBe('files');
  });

  it('getCellValue returns hidden file name', () => {
    expect(getCellValue(hiddenFile, 'Name')).toBe('.gitignore');
  });

  it('getCellValue returns hidden directory name', () => {
    expect(getCellValue(hiddenDir, 'Name')).toBe('.config');
  });

  it('hidden entries have IsHidden true', () => {
    expect(hiddenFile.IsHidden).toBe(true);
    expect(hiddenDir.IsHidden).toBe(true);
  });
});

describe('empty directory', () => {
  it('detectViewType returns files for empty array', () => {
    expect(detectViewType([])).toBe('files');
  });

  it('columnsForView still returns fileColumns for empty directory', () => {
    const vt = detectViewType([]);
    expect(columnsForView(vt)).toBe(fileColumns);
  });

  it('viewLabel returns "items" for empty directory', () => {
    const vt = detectViewType([]);
    expect(viewLabel(vt)).toBe('items');
  });

  it('sortItems returns empty array for empty input', () => {
    expect(sortItems([], 'Name', 'asc')).toEqual([]);
  });

  it('pageItems returns empty array for empty input', () => {
    expect(pageItems([], 0, 50)).toEqual([]);
  });

  it('totalPages returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });
});

describe('sortItems for file entries', () => {
  const items = [
    { Name: 'zebra.txt', Size: 100 },
    { Name: 'alpha.txt', Size: 300 },
    { Name: 'middle.txt', Size: 200 },
  ];

  it('returns items unchanged when sortColumn is null', () => {
    expect(sortItems(items, null, 'asc')).toBe(items);
  });

  it('sorts by Name ascending', () => {
    const sorted = sortItems(items, 'Name', 'asc');
    expect(sorted.map((i) => i.Name)).toEqual(['alpha.txt', 'middle.txt', 'zebra.txt']);
  });

  it('sorts by Name descending', () => {
    const sorted = sortItems(items, 'Name', 'desc');
    expect(sorted.map((i) => i.Name)).toEqual(['zebra.txt', 'middle.txt', 'alpha.txt']);
  });

  it('sorts by Size ascending', () => {
    const sorted = sortItems(items, 'Size', 'asc');
    expect(sorted.map((i) => i.Size)).toEqual([100, 200, 300]);
  });

  it('sorts by Size descending', () => {
    const sorted = sortItems(items, 'Size', 'desc');
    expect(sorted.map((i) => i.Size)).toEqual([300, 200, 100]);
  });

  it('does not mutate the original array', () => {
    const original = [...items];
    sortItems(items, 'Name', 'asc');
    expect(items).toEqual(original);
  });

  it('handles null values by pushing them to end in ascending order', () => {
    const entries = [
      { Extension: '.ts' },
      { Extension: null },
      { Extension: '.js' },
    ];
    const sorted = sortItems(entries, 'Extension', 'asc');
    expect(sorted[0].Extension).toBe('.js');
    expect(sorted[1].Extension).toBe('.ts');
    expect(sorted[2].Extension).toBeNull();
  });
});

describe('sortIndicator (re-exported from service-grid)', () => {
  it('returns empty string when column is not sorted', () => {
    expect(sortIndicator('Name', 'Size', 'asc')).toBe('');
  });

  it('returns empty string when sortColumn is null', () => {
    expect(sortIndicator(null, 'Name', 'asc')).toBe('');
  });

  it('returns up arrow for ascending sort', () => {
    expect(sortIndicator('Name', 'Name', 'asc')).toBe(' \u25B2');
  });

  it('returns down arrow for descending sort', () => {
    expect(sortIndicator('Name', 'Name', 'desc')).toBe(' \u25BC');
  });
});

describe('toggleSort (re-exported from process-grid)', () => {
  it('sets new column to ascending', () => {
    const result = toggleSort('Name', null, 'asc');
    expect(result.sortColumn).toBe('Name');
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

  it('resets to ascending when switching columns', () => {
    const result = toggleSort('Size', 'Name', 'desc');
    expect(result.sortColumn).toBe('Size');
    expect(result.sortDirection).toBe('asc');
  });
});

describe('pageItems (re-exported from process-grid)', () => {
  it('returns first page', () => {
    const items = [1, 2, 3, 4, 5];
    expect(pageItems(items, 0, 3)).toEqual([1, 2, 3]);
  });

  it('returns second page', () => {
    const items = [1, 2, 3, 4, 5];
    expect(pageItems(items, 1, 3)).toEqual([4, 5]);
  });

  it('returns empty for page beyond items', () => {
    expect(pageItems([1, 2, 3], 5, 3)).toEqual([]);
  });

  it('returns all items when page size exceeds length', () => {
    expect(pageItems([1, 2, 3], 0, 50)).toEqual([1, 2, 3]);
  });
});

describe('totalPages (re-exported from process-grid)', () => {
  it('returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });

  it('returns 1 when items fit in one page', () => {
    expect(totalPages(10, 50)).toBe(1);
  });

  it('returns 2 when items exceed one page', () => {
    expect(totalPages(51, 50)).toBe(2);
  });

  it('rounds up for partial last page', () => {
    expect(totalPages(101, 50)).toBe(3);
  });
});

describe('search result entries', () => {
  const searchItems = [
    { Name: 'app.ts', MatchLine: 'import { foo }', MatchLineNumber: 1, SizeHuman: '2 KB' },
    { Name: 'lib.ts', MatchLine: 'export const foo', MatchLineNumber: 15, SizeHuman: '5 KB' },
  ];

  it('detects search view type', () => {
    expect(detectViewType(searchItems)).toBe('search');
  });

  it('getCellValue returns MatchLine', () => {
    expect(getCellValue(searchItems[0], 'MatchLine')).toBe('import { foo }');
  });

  it('getCellValue returns MatchLineNumber as string', () => {
    expect(getCellValue(searchItems[0], 'MatchLineNumber')).toBe('1');
  });

  it('sorts search results by MatchLineNumber ascending', () => {
    const reversed = [...searchItems].reverse();
    const sorted = sortItems(reversed, 'MatchLineNumber', 'asc');
    expect(sorted.map((i) => i.MatchLineNumber)).toEqual([1, 15]);
  });
});

describe('disk usage entries', () => {
  const diskItems = [
    { Name: 'src', SizeHuman: '1.2 GB', FileCount: 500, DirectoryCount: 50 },
    { Name: 'node_modules', SizeHuman: '800 MB', FileCount: 30000, DirectoryCount: 3000 },
  ];

  it('detects diskUsage view type', () => {
    expect(detectViewType(diskItems)).toBe('diskUsage');
  });

  it('getCellValue returns FileCount as string', () => {
    expect(getCellValue(diskItems[0], 'FileCount')).toBe('500');
  });

  it('getCellValue returns DirectoryCount as string', () => {
    expect(getCellValue(diskItems[0], 'DirectoryCount')).toBe('50');
  });

  it('sorts disk usage by FileCount ascending', () => {
    const sorted = sortItems(diskItems, 'FileCount', 'asc');
    expect(sorted.map((i) => i.FileCount)).toEqual([500, 30000]);
  });

  it('sorts disk usage by FileCount descending', () => {
    const sorted = sortItems(diskItems, 'FileCount', 'desc');
    expect(sorted.map((i) => i.FileCount)).toEqual([30000, 500]);
  });
});
