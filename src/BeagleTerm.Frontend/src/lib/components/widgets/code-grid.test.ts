import { describe, it, expect } from 'vitest';
import {
  detectViewType,
  columnsForView,
  viewLabel,
  fileName,
  complexityColor,
  complexityBarWidth,
  kindIcon,
  getCellValue,
  sortIndicator,
  sortItems,
  flattenProjectStats,
  symbolColumns,
  functionColumns,
  typeColumns,
  searchColumns,
} from './code-grid';

describe('detectViewType', () => {
  it('returns "complexity" when data has TotalLines and FunctionCount', () => {
    const data = { TotalLines: 100, FunctionCount: 5, Items: [] };
    expect(detectViewType(data, [])).toBe('complexity');
  });

  it('returns "projectStats" when items is empty and data has TotalFiles', () => {
    const data = { TotalFiles: 12, Items: [] };
    expect(detectViewType(data, [])).toBe('projectStats');
  });

  it('returns "projectStats" when items is empty and data has lowercase totalFiles', () => {
    const data = { totalFiles: 12, Items: [] };
    expect(detectViewType(data, [])).toBe('projectStats');
  });

  it('returns "symbols" when items is empty and no project stats marker', () => {
    expect(detectViewType({}, [])).toBe('symbols');
  });

  it('returns "functions" when first item has CyclomaticComplexity and ParameterCount', () => {
    const items = [{ CyclomaticComplexity: 3, ParameterCount: 2, Name: 'foo' }];
    expect(detectViewType({ Items: items }, items)).toBe('functions');
  });

  it('returns "types" when first item has MemberCount and MethodCount', () => {
    const items = [{ MemberCount: 5, MethodCount: 3, Name: 'MyClass' }];
    expect(detectViewType({ Items: items }, items)).toBe('types');
  });

  it('returns "searchResults" when first item has MatchText and Query', () => {
    const items = [{ MatchText: 'hello', Query: 'hel', FilePath: '/a.ts' }];
    expect(detectViewType({ Items: items }, items)).toBe('searchResults');
  });

  it('returns "symbols" when first item has Kind and FilePath', () => {
    const items = [{ Kind: 'Class', FilePath: '/a.cs', Name: 'Foo' }];
    expect(detectViewType({ Items: items }, items)).toBe('symbols');
  });

  it('returns "symbols" as fallback for unrecognized item shape', () => {
    const items = [{ x: 1 }];
    expect(detectViewType({ Items: items }, items)).toBe('symbols');
  });

  it('prioritizes complexity over item-based detection', () => {
    const items = [{ CyclomaticComplexity: 3, ParameterCount: 2 }];
    const data = { TotalLines: 50, FunctionCount: 2, Items: items };
    expect(detectViewType(data, items)).toBe('complexity');
  });
});

describe('columnsForView', () => {
  it('returns functionColumns for "functions"', () => {
    expect(columnsForView('functions')).toBe(functionColumns);
  });

  it('returns typeColumns for "types"', () => {
    expect(columnsForView('types')).toBe(typeColumns);
  });

  it('returns searchColumns for "searchResults"', () => {
    expect(columnsForView('searchResults')).toBe(searchColumns);
  });

  it('returns symbolColumns for "symbols"', () => {
    expect(columnsForView('symbols')).toBe(symbolColumns);
  });

  it('returns symbolColumns for "complexity" (fallback)', () => {
    expect(columnsForView('complexity')).toBe(symbolColumns);
  });

  it('returns symbolColumns for "projectStats" (fallback)', () => {
    expect(columnsForView('projectStats')).toBe(symbolColumns);
  });
});

describe('viewLabel', () => {
  it('returns "symbols" for symbols', () => {
    expect(viewLabel('symbols')).toBe('symbols');
  });

  it('returns "functions" for functions', () => {
    expect(viewLabel('functions')).toBe('functions');
  });

  it('returns "types" for types', () => {
    expect(viewLabel('types')).toBe('types');
  });

  it('returns "results" for searchResults', () => {
    expect(viewLabel('searchResults')).toBe('results');
  });

  it('returns "complexity" for complexity', () => {
    expect(viewLabel('complexity')).toBe('complexity');
  });

  it('returns "project stats" for projectStats', () => {
    expect(viewLabel('projectStats')).toBe('project stats');
  });
});

describe('fileName', () => {
  it('extracts filename from Unix path', () => {
    expect(fileName('/home/user/src/main.ts')).toBe('main.ts');
  });

  it('extracts filename from Windows path', () => {
    expect(fileName('C:\\Users\\dev\\main.ts')).toBe('main.ts');
  });

  it('returns the string as-is when no separator', () => {
    expect(fileName('main.ts')).toBe('main.ts');
  });

  it('returns "-" for null', () => {
    expect(fileName(null)).toBe('-');
  });

  it('returns "-" for undefined', () => {
    expect(fileName(undefined)).toBe('-');
  });

  it('returns "-" for empty string', () => {
    expect(fileName('')).toBe('-');
  });
});

describe('complexityColor', () => {
  it('returns green for low complexity (0-5)', () => {
    expect(complexityColor(1)).toContain('#22c55e');
    expect(complexityColor(5)).toContain('#22c55e');
  });

  it('returns blue for moderate complexity (6-10)', () => {
    expect(complexityColor(6)).toContain('#3b82f6');
    expect(complexityColor(10)).toContain('#3b82f6');
  });

  it('returns orange for high complexity (11-20)', () => {
    expect(complexityColor(11)).toContain('#f97316');
    expect(complexityColor(20)).toContain('#f97316');
  });

  it('returns red for very high complexity (>20)', () => {
    expect(complexityColor(21)).toContain('#ef4444');
    expect(complexityColor(50)).toContain('#ef4444');
  });

  it('returns green for NaN values', () => {
    expect(complexityColor('abc')).toContain('#22c55e');
  });

  it('returns green for null', () => {
    expect(complexityColor(null)).toContain('#22c55e');
  });
});

describe('complexityBarWidth', () => {
  it('returns 0 for NaN', () => {
    expect(complexityBarWidth('abc')).toBe(0);
  });

  it('returns 0 for zero', () => {
    expect(complexityBarWidth(0)).toBe(0);
  });

  it('returns 0 for negative', () => {
    expect(complexityBarWidth(-1)).toBe(0);
  });

  it('scales by 4x', () => {
    expect(complexityBarWidth(5)).toBe(20);
    expect(complexityBarWidth(10)).toBe(40);
  });

  it('caps at 100', () => {
    expect(complexityBarWidth(25)).toBe(100);
    expect(complexityBarWidth(50)).toBe(100);
  });
});

describe('kindIcon', () => {
  it('returns "C" for Class', () => {
    expect(kindIcon('Class')).toBe('C');
  });

  it('returns "I" for Interface', () => {
    expect(kindIcon('Interface')).toBe('I');
  });

  it('returns "S" for Struct', () => {
    expect(kindIcon('Struct')).toBe('S');
  });

  it('returns "E" for Enum', () => {
    expect(kindIcon('Enum')).toBe('E');
  });

  it('returns "R" for Record', () => {
    expect(kindIcon('Record')).toBe('R');
  });

  it('returns "f" for Function', () => {
    expect(kindIcon('Function')).toBe('f');
  });

  it('returns "f" for Method', () => {
    expect(kindIcon('Method')).toBe('f');
  });

  it('returns "p" for Property', () => {
    expect(kindIcon('Property')).toBe('p');
  });

  it('returns "F" for Field', () => {
    expect(kindIcon('Field')).toBe('F');
  });

  it('returns "c" for Constructor', () => {
    expect(kindIcon('Constructor')).toBe('c');
  });

  it('returns "N" for Namespace', () => {
    expect(kindIcon('Namespace')).toBe('N');
  });

  it('returns "M" for Module', () => {
    expect(kindIcon('Module')).toBe('M');
  });

  it('returns "v" for Variable', () => {
    expect(kindIcon('Variable')).toBe('v');
  });

  it('returns "v" for Constant', () => {
    expect(kindIcon('Constant')).toBe('v');
  });

  it('returns "?" for unknown kind', () => {
    expect(kindIcon('Widget')).toBe('?');
  });
});

describe('getCellValue', () => {
  it('returns fileName for FilePath key', () => {
    expect(getCellValue({ FilePath: '/src/main.ts' }, 'FilePath')).toBe('main.ts');
  });

  it('returns empty string for CyclomaticComplexity key', () => {
    expect(getCellValue({ CyclomaticComplexity: 5 }, 'CyclomaticComplexity')).toBe('');
  });

  it('returns empty string for Kind key', () => {
    expect(getCellValue({ Kind: 'Class' }, 'Kind')).toBe('');
  });

  it('returns "-" for null value', () => {
    expect(getCellValue({ Name: null }, 'Name')).toBe('-');
  });

  it('returns "-" for undefined value', () => {
    expect(getCellValue({}, 'Name')).toBe('-');
  });

  it('returns stringified value for normal keys', () => {
    expect(getCellValue({ Line: 42 }, 'Line')).toBe('42');
    expect(getCellValue({ Name: 'foo' }, 'Name')).toBe('foo');
  });
});

describe('sortIndicator', () => {
  it('returns empty string when column is not the sort column', () => {
    expect(sortIndicator('Name', 'Line', 'asc')).toBe('');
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

describe('sortItems', () => {
  const items = [
    { Name: 'beta', Line: 20 },
    { Name: 'alpha', Line: 10 },
    { Name: 'gamma', Line: 30 },
  ];

  it('returns items unchanged when sortColumn is null', () => {
    expect(sortItems(items, null, 'asc')).toBe(items);
  });

  it('sorts strings ascending', () => {
    const sorted = sortItems(items, 'Name', 'asc');
    expect(sorted.map((i) => i.Name)).toEqual(['alpha', 'beta', 'gamma']);
  });

  it('sorts strings descending', () => {
    const sorted = sortItems(items, 'Name', 'desc');
    expect(sorted.map((i) => i.Name)).toEqual(['gamma', 'beta', 'alpha']);
  });

  it('sorts numbers ascending', () => {
    const sorted = sortItems(items, 'Line', 'asc');
    expect(sorted.map((i) => i.Line)).toEqual([10, 20, 30]);
  });

  it('sorts numbers descending', () => {
    const sorted = sortItems(items, 'Line', 'desc');
    expect(sorted.map((i) => i.Line)).toEqual([30, 20, 10]);
  });

  it('does not mutate the original array', () => {
    const original = [...items];
    sortItems(items, 'Name', 'asc');
    expect(items).toEqual(original);
  });

  it('handles null values by pushing them to the end in ascending order', () => {
    const withNull = [
      { Name: 'alpha', Line: 10 },
      { Name: null, Line: null },
      { Name: 'beta', Line: 20 },
    ];
    const sorted = sortItems(withNull, 'Name', 'asc');
    expect(sorted[0].Name).toBe('alpha');
    expect(sorted[1].Name).toBe('beta');
    expect(sorted[2].Name).toBeNull();
  });

  it('handles undefined values by pushing them to the end in ascending order', () => {
    const withUndefined = [
      { Name: 'alpha' },
      {},
      { Name: 'beta' },
    ];
    const sorted = sortItems(withUndefined, 'Name', 'asc');
    expect(sorted[0].Name).toBe('alpha');
    expect(sorted[1].Name).toBe('beta');
    expect(sorted[2].Name).toBeUndefined();
  });
});

describe('flattenProjectStats', () => {
  it('returns flat key-value pairs from simple properties', () => {
    const data = { FileCount: 10, LineCount: 500 };
    expect(flattenProjectStats(data)).toEqual([
      ['FileCount', '10'],
      ['LineCount', '500'],
    ]);
  });

  it('flattens nested objects', () => {
    const data = { Languages: { TypeScript: 50, Go: 30 } };
    expect(flattenProjectStats(data)).toEqual([
      ['TypeScript', '50'],
      ['Go', '30'],
    ]);
  });

  it('skips Items, ItemCount, and Error keys', () => {
    const data = { Items: [], ItemCount: 0, Error: null, FileCount: 5 };
    expect(flattenProjectStats(data)).toEqual([['FileCount', '5']]);
  });

  it('returns empty array for data with only reserved keys', () => {
    expect(flattenProjectStats({ Items: [], ItemCount: 0 })).toEqual([]);
  });

  it('mixes flat and nested values', () => {
    const data = { TotalFiles: 42, Breakdown: { src: 30, test: 12 } };
    expect(flattenProjectStats(data)).toEqual([
      ['TotalFiles', '42'],
      ['src', '30'],
      ['test', '12'],
    ]);
  });
});
