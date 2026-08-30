import { describe, it, expect } from 'vitest';
import {
  isNumericType,
  formatCellValue,
  formatExecutionTime,
  extractColumns,
  extractRows,
  extractRowCount,
  sortItems,
  sortIndicator,
  pageItems,
  totalPages,
  toggleSort,
} from './db-result-grid';

describe('isNumericType', () => {
  it('returns true for INTEGER', () => {
    expect(isNumericType('INTEGER')).toBe(true);
  });

  it('returns true for lowercase integer', () => {
    expect(isNumericType('integer')).toBe(true);
  });

  it('returns true for REAL', () => {
    expect(isNumericType('REAL')).toBe(true);
  });

  it('returns true for NUMERIC', () => {
    expect(isNumericType('NUMERIC')).toBe(true);
  });

  it('returns true for FLOAT', () => {
    expect(isNumericType('FLOAT')).toBe(true);
  });

  it('returns true for DOUBLE', () => {
    expect(isNumericType('DOUBLE')).toBe(true);
  });

  it('returns true for DECIMAL', () => {
    expect(isNumericType('DECIMAL')).toBe(true);
  });

  it('returns true for INT', () => {
    expect(isNumericType('INT')).toBe(true);
  });

  it('returns true for BIGINT', () => {
    expect(isNumericType('BIGINT')).toBe(true);
  });

  it('returns true for SMALLINT', () => {
    expect(isNumericType('SMALLINT')).toBe(true);
  });

  it('returns true for TINYINT', () => {
    expect(isNumericType('TINYINT')).toBe(true);
  });

  it('returns false for TEXT', () => {
    expect(isNumericType('TEXT')).toBe(false);
  });

  it('returns false for VARCHAR', () => {
    expect(isNumericType('VARCHAR')).toBe(false);
  });

  it('returns false for BLOB', () => {
    expect(isNumericType('BLOB')).toBe(false);
  });

  it('returns false for BOOLEAN', () => {
    expect(isNumericType('BOOLEAN')).toBe(false);
  });

  it('returns false for DATE', () => {
    expect(isNumericType('DATE')).toBe(false);
  });

  it('handles mixed case', () => {
    expect(isNumericType('Float')).toBe(true);
    expect(isNumericType('bigInt')).toBe(true);
  });
});

describe('formatCellValue', () => {
  it('returns "NULL" for null', () => {
    expect(formatCellValue(null)).toBe('NULL');
  });

  it('returns "NULL" for undefined', () => {
    expect(formatCellValue(undefined)).toBe('NULL');
  });

  it('returns string value as-is', () => {
    expect(formatCellValue('hello')).toBe('hello');
  });

  it('returns number as string', () => {
    expect(formatCellValue(42)).toBe('42');
  });

  it('returns zero as string', () => {
    expect(formatCellValue(0)).toBe('0');
  });

  it('returns boolean true as string', () => {
    expect(formatCellValue(true)).toBe('true');
  });

  it('returns boolean false as string', () => {
    expect(formatCellValue(false)).toBe('false');
  });

  it('returns empty string as-is', () => {
    expect(formatCellValue('')).toBe('');
  });

  it('returns float as string', () => {
    expect(formatCellValue(3.14)).toBe('3.14');
  });
});

describe('formatExecutionTime', () => {
  it('returns empty string for null', () => {
    expect(formatExecutionTime(null)).toBe('');
  });

  it('formats milliseconds under 1000', () => {
    expect(formatExecutionTime(42)).toBe('42ms');
  });

  it('formats zero milliseconds', () => {
    expect(formatExecutionTime(0)).toBe('0ms');
  });

  it('formats fractional milliseconds by rounding', () => {
    expect(formatExecutionTime(1.7)).toBe('2ms');
  });

  it('formats exactly 1000ms as seconds', () => {
    expect(formatExecutionTime(1000)).toBe('1.00s');
  });

  it('formats large millisecond values as seconds', () => {
    expect(formatExecutionTime(2500)).toBe('2.50s');
  });

  it('formats TimeSpan "00:00:00.0012345" as milliseconds', () => {
    const result = formatExecutionTime('00:00:00.0012345');
    expect(result).toBe('1ms');
  });

  it('formats TimeSpan "00:00:01.0000000" as seconds', () => {
    expect(formatExecutionTime('00:00:01.0000000')).toBe('1.00s');
  });

  it('formats TimeSpan with hours', () => {
    const result = formatExecutionTime('01:00:00.0000000');
    expect(result).toBe('3600.00s');
  });

  it('formats TimeSpan with minutes', () => {
    const result = formatExecutionTime('00:02:30.0000000');
    expect(result).toBe('150.00s');
  });

  it('formats TimeSpan without fractional part', () => {
    expect(formatExecutionTime('00:00:05')).toBe('5.00s');
  });

  it('formats short TimeSpan as milliseconds', () => {
    expect(formatExecutionTime('00:00:00.5000000')).toBe('500ms');
  });

  it('returns non-TimeSpan string as-is', () => {
    expect(formatExecutionTime('fast')).toBe('fast');
  });

  it('returns empty TimeSpan-like string as-is when no match', () => {
    expect(formatExecutionTime('abc')).toBe('abc');
  });
});

describe('extractColumns', () => {
  it('returns Columns array from data', () => {
    const data = {
      Columns: [
        { Name: 'id', DataType: 'INTEGER' },
        { Name: 'name', DataType: 'TEXT' },
      ],
    };
    expect(extractColumns(data)).toEqual([
      { Name: 'id', DataType: 'INTEGER' },
      { Name: 'name', DataType: 'TEXT' },
    ]);
  });

  it('returns empty array when Columns is missing', () => {
    expect(extractColumns({})).toEqual([]);
  });

  it('returns empty array when Columns is null', () => {
    expect(extractColumns({ Columns: null })).toEqual([]);
  });
});

describe('extractRows', () => {
  it('returns Rows array from data', () => {
    const data = { Rows: [{ id: 1 }, { id: 2 }] };
    expect(extractRows(data)).toEqual([{ id: 1 }, { id: 2 }]);
  });

  it('returns empty array when Rows is missing', () => {
    expect(extractRows({})).toEqual([]);
  });

  it('returns empty array when Rows is null', () => {
    expect(extractRows({ Rows: null })).toEqual([]);
  });
});

describe('extractRowCount', () => {
  it('returns RowCount from data', () => {
    const data = { RowCount: 100, Rows: [{ id: 1 }] };
    expect(extractRowCount(data)).toBe(100);
  });

  it('falls back to Rows length when RowCount is missing', () => {
    const data = { Rows: [{ id: 1 }, { id: 2 }, { id: 3 }] };
    expect(extractRowCount(data)).toBe(3);
  });

  it('returns 0 when both RowCount and Rows are missing', () => {
    expect(extractRowCount({})).toBe(0);
  });
});

describe('empty result set', () => {
  it('extractColumns returns empty for no columns', () => {
    expect(extractColumns({ Columns: [] })).toEqual([]);
  });

  it('extractRows returns empty for no rows', () => {
    expect(extractRows({ Rows: [] })).toEqual([]);
  });

  it('extractRowCount returns 0 for empty rows and no count', () => {
    expect(extractRowCount({ Rows: [] })).toBe(0);
  });

  it('sortItems returns empty for empty input', () => {
    expect(sortItems([], 'Name', 'asc')).toEqual([]);
  });

  it('pageItems returns empty for empty input', () => {
    expect(pageItems([], 0, 50)).toEqual([]);
  });

  it('totalPages returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });
});

describe('null value handling in rows', () => {
  const columns = [
    { Name: 'id', DataType: 'INTEGER' },
    { Name: 'name', DataType: 'TEXT' },
    { Name: 'email', DataType: 'TEXT' },
  ];

  const rows = [
    { id: 1, name: 'Alice', email: null },
    { id: 2, name: null, email: 'bob@test.com' },
    { id: null, name: 'Charlie', email: 'charlie@test.com' },
  ];

  it('formatCellValue renders null as "NULL"', () => {
    expect(formatCellValue(rows[0].email)).toBe('NULL');
  });

  it('formatCellValue renders non-null correctly', () => {
    expect(formatCellValue(rows[0].name)).toBe('Alice');
  });

  it('formatCellValue renders undefined as "NULL" for missing keys', () => {
    expect(formatCellValue((rows[0] as Record<string, unknown>)['nonexistent'])).toBe('NULL');
  });

  it('all columns produce formatted values for each row', () => {
    for (const row of rows) {
      for (const col of columns) {
        const value = (row as Record<string, unknown>)[col.Name];
        const formatted = formatCellValue(value);

        // `typeof formatted === 'string'` is guaranteed by the signature and can never fail.
        // What matters is that the cell CARRIES ITS VALUE: a null renders as the sentinel
        // rather than as blank, and anything else renders as itself. Non-empty alone would
        // accept a formatter that turned every cell into the same placeholder.
        expect(formatted).toBe(value === null || value === undefined ? 'NULL' : String(value));
        expect(formatted.length).toBeGreaterThan(0);
      }
    }
  });
});

describe('sorting rows', () => {
  const rows = [
    { id: 3, name: 'Charlie', score: 85 },
    { id: 1, name: 'Alice', score: 92 },
    { id: 2, name: 'Bob', score: 78 },
  ];

  it('returns rows unchanged when sortColumn is null', () => {
    expect(sortItems(rows, null, 'asc')).toBe(rows);
  });

  it('sorts by string column ascending', () => {
    const sorted = sortItems(rows, 'name', 'asc');
    expect(sorted.map((r) => r.name)).toEqual(['Alice', 'Bob', 'Charlie']);
  });

  it('sorts by string column descending', () => {
    const sorted = sortItems(rows, 'name', 'desc');
    expect(sorted.map((r) => r.name)).toEqual(['Charlie', 'Bob', 'Alice']);
  });

  it('sorts by numeric column ascending', () => {
    const sorted = sortItems(rows, 'score', 'asc');
    expect(sorted.map((r) => r.score)).toEqual([78, 85, 92]);
  });

  it('sorts by numeric column descending', () => {
    const sorted = sortItems(rows, 'score', 'desc');
    expect(sorted.map((r) => r.score)).toEqual([92, 85, 78]);
  });

  it('does not mutate the original array', () => {
    const original = [...rows];
    sortItems(rows, 'name', 'asc');
    expect(rows).toEqual(original);
  });

  it('handles null values by pushing them to end in ascending order', () => {
    const entries = [
      { name: 'Bob' },
      { name: null },
      { name: 'Alice' },
    ];
    const sorted = sortItems(entries, 'name', 'asc');
    expect(sorted[0].name).toBe('Alice');
    expect(sorted[1].name).toBe('Bob');
    expect(sorted[2].name).toBeNull();
  });

  it('handles null values by pushing them to start in descending order', () => {
    const entries = [
      { name: 'Bob' },
      { name: null },
      { name: 'Alice' },
    ];
    const sorted = sortItems(entries, 'name', 'desc');
    expect(sorted[0].name).toBeNull();
    expect(sorted[1].name).toBe('Bob');
    expect(sorted[2].name).toBe('Alice');
  });
});

describe('sortIndicator (re-exported from service-grid)', () => {
  it('returns empty string when column is not sorted', () => {
    expect(sortIndicator('id', 'name', 'asc')).toBe('');
  });

  it('returns empty string when sortColumn is null', () => {
    expect(sortIndicator(null, 'name', 'asc')).toBe('');
  });

  it('returns up arrow for ascending sort', () => {
    expect(sortIndicator('name', 'name', 'asc')).toBe(' \u25B2');
  });

  it('returns down arrow for descending sort', () => {
    expect(sortIndicator('name', 'name', 'desc')).toBe(' \u25BC');
  });
});

describe('toggleSort (re-exported from process-grid)', () => {
  it('sets new column to ascending', () => {
    const result = toggleSort('name', null, 'asc');
    expect(result.sortColumn).toBe('name');
    expect(result.sortDirection).toBe('asc');
  });

  it('toggles from ascending to descending on same column', () => {
    const result = toggleSort('name', 'name', 'asc');
    expect(result.sortColumn).toBe('name');
    expect(result.sortDirection).toBe('desc');
  });

  it('toggles from descending to ascending on same column', () => {
    const result = toggleSort('name', 'name', 'desc');
    expect(result.sortColumn).toBe('name');
    expect(result.sortDirection).toBe('asc');
  });

  it('resets to ascending when switching columns', () => {
    const result = toggleSort('score', 'name', 'desc');
    expect(result.sortColumn).toBe('score');
    expect(result.sortDirection).toBe('asc');
  });
});

describe('pagination (large result truncation)', () => {
  it('returns first page of results', () => {
    const items = Array.from({ length: 120 }, (_, i) => ({ id: i }));
    const page = pageItems(items, 0, 50);
    expect(page).toHaveLength(50);
    expect(page[0].id).toBe(0);
    expect(page[49].id).toBe(49);
  });

  it('returns second page of results', () => {
    const items = Array.from({ length: 120 }, (_, i) => ({ id: i }));
    const page = pageItems(items, 1, 50);
    expect(page).toHaveLength(50);
    expect(page[0].id).toBe(50);
    expect(page[49].id).toBe(99);
  });

  it('returns partial last page', () => {
    const items = Array.from({ length: 120 }, (_, i) => ({ id: i }));
    const page = pageItems(items, 2, 50);
    expect(page).toHaveLength(20);
    expect(page[0].id).toBe(100);
    expect(page[19].id).toBe(119);
  });

  it('returns empty for page beyond items', () => {
    const items = Array.from({ length: 50 }, (_, i) => ({ id: i }));
    expect(pageItems(items, 5, 50)).toEqual([]);
  });

  it('returns all items when page size exceeds length', () => {
    const items = [{ id: 1 }, { id: 2 }, { id: 3 }];
    expect(pageItems(items, 0, 50)).toEqual(items);
  });

  it('totalPages returns 1 for items fitting in one page', () => {
    expect(totalPages(50, 50)).toBe(1);
  });

  it('totalPages returns 2 for 51 items at page size 50', () => {
    expect(totalPages(51, 50)).toBe(2);
  });

  it('totalPages returns 3 for 120 items at page size 50', () => {
    expect(totalPages(120, 50)).toBe(3);
  });

  it('totalPages returns 1 for zero items', () => {
    expect(totalPages(0, 50)).toBe(1);
  });
});

describe('column/row rendering integration', () => {
  const data = {
    Columns: [
      { Name: 'id', DataType: 'INTEGER' },
      { Name: 'name', DataType: 'TEXT' },
      { Name: 'balance', DataType: 'DECIMAL' },
    ],
    Rows: [
      { id: 1, name: 'Alice', balance: 100.5 },
      { id: 2, name: 'Bob', balance: null },
      { id: 3, name: null, balance: 250.0 },
    ],
    RowCount: 3,
    ExecutionTime: 42,
    Query: 'SELECT * FROM users',
  };

  it('extracts all columns', () => {
    const columns = extractColumns(data);
    expect(columns).toHaveLength(3);
    expect(columns.map((c) => c.Name)).toEqual(['id', 'name', 'balance']);
  });

  it('identifies numeric columns', () => {
    const columns = extractColumns(data);
    expect(isNumericType(columns[0].DataType)).toBe(true);
    expect(isNumericType(columns[1].DataType)).toBe(false);
    expect(isNumericType(columns[2].DataType)).toBe(true);
  });

  it('extracts all rows', () => {
    expect(extractRows(data)).toHaveLength(3);
  });

  it('extracts row count', () => {
    expect(extractRowCount(data)).toBe(3);
  });

  it('formats each cell value correctly', () => {
    const rows = extractRows(data);
    const columns = extractColumns(data);

    // Row 0: all values present
    expect(formatCellValue(rows[0][columns[0].Name])).toBe('1');
    expect(formatCellValue(rows[0][columns[1].Name])).toBe('Alice');
    expect(formatCellValue(rows[0][columns[2].Name])).toBe('100.5');

    // Row 1: balance is null
    expect(formatCellValue(rows[1][columns[2].Name])).toBe('NULL');

    // Row 2: name is null
    expect(formatCellValue(rows[2][columns[1].Name])).toBe('NULL');
  });

  it('formats execution time', () => {
    expect(formatExecutionTime(data.ExecutionTime)).toBe('42ms');
  });

  it('sorts rows by numeric column', () => {
    const rows = extractRows(data);
    const sorted = sortItems(rows, 'id', 'desc');
    expect(sorted.map((r) => r.id)).toEqual([3, 2, 1]);
  });

  it('paginates large result sets', () => {
    const largeRows = Array.from({ length: 200 }, (_, i) => ({
      id: i + 1,
      name: `User ${i + 1}`,
      balance: Math.random() * 1000,
    }));
    const largeData = { ...data, Rows: largeRows, RowCount: 200 };

    expect(extractRowCount(largeData)).toBe(200);
    expect(totalPages(200, 50)).toBe(4);

    const page0 = pageItems(largeRows, 0, 50);
    expect(page0).toHaveLength(50);
    expect(page0[0].id).toBe(1);

    const page3 = pageItems(largeRows, 3, 50);
    expect(page3).toHaveLength(50);
    expect(page3[0].id).toBe(151);
  });
});
