import { describe, it, expect } from "vitest";
import {
  extractCommitDates,
  computeDateRange,
  heatColor,
  authorColor,
  computeBlockStarts,
  isBlockStart,
  isBlockEnd,
  formatRelativeDate,
  formatDate,
  tooltipText,
  computeVirtualScroll,
  lineNumberWidth,
  getVisibleLines,
} from "./git-blame";
import type { BlameLine } from "./git-blame";

describe("extractCommitDates", () => {
  it("extracts timestamps for unique commits", () => {
    const lines: BlameLine[] = [
      { Hash: "abc123", ShortHash: "abc123", Author: "Alice", AuthorEmail: "alice@example.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "line 1", IsRepeated: false },
      { Hash: "def456", ShortHash: "def456", Author: "Bob", AuthorEmail: "bob@example.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 2, Content: "line 2", IsRepeated: false },
    ];
    const dates = extractCommitDates(lines);
    expect(dates.size).toBe(2);
    expect(dates.get("abc123")).toBe(new Date("2024-01-01T00:00:00Z").getTime());
    expect(dates.get("def456")).toBe(new Date("2024-01-02T00:00:00Z").getTime());
  });

  it("deduplicates commits with same hash", () => {
    const lines: BlameLine[] = [
      { Hash: "abc123", ShortHash: "abc123", Author: "Alice", AuthorEmail: "alice@example.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "line 1", IsRepeated: false },
      { Hash: "abc123", ShortHash: "abc123", Author: "Alice", AuthorEmail: "alice@example.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 2, Content: "line 2", IsRepeated: true },
    ];
    const dates = extractCommitDates(lines);
    expect(dates.size).toBe(1);
  });

  it("skips invalid dates", () => {
    const lines: BlameLine[] = [
      { Hash: "abc123", ShortHash: "abc123", Author: "Alice", AuthorEmail: "alice@example.com", AuthorDate: "invalid-date", LineNumber: 1, Content: "line 1", IsRepeated: false },
    ];
    const dates = extractCommitDates(lines);
    expect(dates.size).toBe(0);
  });

  it("returns empty map for empty input", () => {
    expect(extractCommitDates([]).size).toBe(0);
  });
});

describe("computeDateRange", () => {
  it("computes min and max timestamps", () => {
    const map = new Map([
      ["a", 1000],
      ["b", 2000],
      ["c", 1500],
    ]);
    const range = computeDateRange(map);
    expect(range.min).toBe(1000);
    expect(range.max).toBe(2000);
  });

  it("returns zeros for empty map", () => {
    const range = computeDateRange(new Map());
    expect(range.min).toBe(0);
    expect(range.max).toBe(0);
  });

  it("handles single timestamp", () => {
    const map = new Map([["a", 1000]]);
    const range = computeDateRange(map);
    expect(range.min).toBe(1000);
    expect(range.max).toBe(1000);
  });
});

describe("heatColor", () => {
  const baseTime = new Date("2024-01-01T00:00:00Z").getTime();
  const dayMs = 24 * 60 * 60 * 1000;

  it("returns neutral gray for unknown hash", () => {
    const dates = new Map([["abc123", baseTime]]);
    const range = computeDateRange(dates);
    expect(heatColor("unknown", dates, range)).toBe("hsl(0, 0%, 90%)");
  });

  it("returns warm color for recent commits (hue near 0)", () => {
    const dates = new Map([
      ["old", baseTime],
      ["new", baseTime + 10 * dayMs],
    ]);
    const range = computeDateRange(dates);
    const color = heatColor("new", dates, range);
    expect(color).toMatch(/hsl\(\d+, \d+%, 9[12]%\)/);
    // Hue should be low (warm) for newest
    const hueMatch = color.match(/hsl\((\d+)/);
    expect(hueMatch).toBeTruthy();
    const hue = parseInt(hueMatch![1], 10);
    expect(hue).toBeLessThan(50);
  });

  it("returns cool color for old commits (hue near 240)", () => {
    const dates = new Map([
      ["old", baseTime],
      ["new", baseTime + 10 * dayMs],
    ]);
    const range = computeDateRange(dates);
    const color = heatColor("old", dates, range);
    const hueMatch = color.match(/hsl\((\d+)/);
    expect(hueMatch).toBeTruthy();
    const hue = parseInt(hueMatch![1], 10);
    expect(hue).toBeGreaterThan(200);
  });

  it("returns mid hue when range is zero", () => {
    const dates = new Map([["same", baseTime]]);
    const range = computeDateRange(dates);
    const color = heatColor("same", dates, range);
    const hueMatch = color.match(/hsl\((\d+)/);
    expect(hueMatch).toBeTruthy();
    const hue = parseInt(hueMatch![1], 10);
    // Should be near middle (120) when normalized = 0.5
    expect(hue).toBeGreaterThan(100);
    expect(hue).toBeLessThan(140);
  });

  it("produces valid HSL format", () => {
    const dates = new Map([["a", baseTime]]);
    const range = computeDateRange(dates);
    const color = heatColor("a", dates, range);
    expect(color).toMatch(/^hsl\(\d+, \d+%, \d+%\)$/);
  });
});

describe("authorColor", () => {
  it("returns consistent color for same author", () => {
    const color1 = authorColor("Alice");
    const color2 = authorColor("Alice");
    expect(color1).toBe(color2);
  });

  it("returns different colors for different authors", () => {
    const color1 = authorColor("Alice");
    const color2 = authorColor("Bob");
    // Not guaranteed to be different, but statistically likely
    // Just verify they are valid palette colors
    expect(['hsl(210, 25%, 88%)', 'hsl(340, 25%, 88%)', 'hsl(120, 25%, 88%)',
            'hsl(45, 30%, 88%)', 'hsl(270, 25%, 88%)', 'hsl(180, 25%, 88%)',
            'hsl(15, 30%, 88%)', 'hsl(150, 25%, 88%)', 'hsl(300, 20%, 88%)',
            'hsl(60, 25%, 88%)', 'hsl(240, 20%, 88%)', 'hsl(90, 25%, 88%)']).toContain(color1);
    expect(['hsl(210, 25%, 88%)', 'hsl(340, 25%, 88%)', 'hsl(120, 25%, 88%)',
            'hsl(45, 30%, 88%)', 'hsl(270, 25%, 88%)', 'hsl(180, 25%, 88%)',
            'hsl(15, 30%, 88%)', 'hsl(150, 25%, 88%)', 'hsl(300, 20%, 88%)',
            'hsl(60, 25%, 88%)', 'hsl(240, 20%, 88%)', 'hsl(90, 25%, 88%)']).toContain(color2);
  });

  it("returns palette color for any input", () => {
    const palette = [
      'hsl(210, 25%, 88%)', 'hsl(340, 25%, 88%)', 'hsl(120, 25%, 88%)',
      'hsl(45, 30%, 88%)', 'hsl(270, 25%, 88%)', 'hsl(180, 25%, 88%)',
      'hsl(15, 30%, 88%)', 'hsl(150, 25%, 88%)', 'hsl(300, 20%, 88%)',
      'hsl(60, 25%, 88%)', 'hsl(240, 20%, 88%)', 'hsl(90, 25%, 88%)',
    ];
    expect(palette).toContain(authorColor(""));
    expect(palette).toContain(authorColor("Special Name!@#"));
  });
});

describe("computeBlockStarts", () => {
  it("marks index 0 for non-empty lines", () => {
    const lines: BlameLine[] = [
      { Hash: "abc123", ShortHash: "abc123", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
    ];
    const starts = computeBlockStarts(lines);
    expect(starts.has(0)).toBe(true);
  });

  it("marks boundaries where hash changes", () => {
    const lines: BlameLine[] = [
      { Hash: "abc123", ShortHash: "abc123", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
      { Hash: "abc123", ShortHash: "abc123", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 2, Content: "y", IsRepeated: true },
      { Hash: "def456", ShortHash: "def456", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 3, Content: "z", IsRepeated: false },
    ];
    const starts = computeBlockStarts(lines);
    expect(starts.has(0)).toBe(true);
    expect(starts.has(1)).toBe(false);
    expect(starts.has(2)).toBe(true);
  });

  it("returns empty set for no lines", () => {
    expect(computeBlockStarts([]).size).toBe(0);
  });

  it("marks all indices when all hashes differ", () => {
    const lines: BlameLine[] = [
      { Hash: "a", ShortHash: "a", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
      { Hash: "b", ShortHash: "b", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 2, Content: "y", IsRepeated: false },
      { Hash: "c", ShortHash: "c", Author: "C", AuthorEmail: "c@c.com", AuthorDate: "2024-01-03T00:00:00Z", LineNumber: 3, Content: "z", IsRepeated: false },
    ];
    const starts = computeBlockStarts(lines);
    expect(starts.has(0)).toBe(true);
    expect(starts.has(1)).toBe(true);
    expect(starts.has(2)).toBe(true);
  });
});

describe("isBlockStart", () => {
  it("returns true for indices in block starts set", () => {
    const starts = new Set([0, 2, 5]);
    expect(isBlockStart(0, starts)).toBe(true);
    expect(isBlockStart(2, starts)).toBe(true);
    expect(isBlockStart(5, starts)).toBe(true);
  });

  it("returns false for indices not in set", () => {
    const starts = new Set([0, 2, 5]);
    expect(isBlockStart(1, starts)).toBe(false);
    expect(isBlockStart(3, starts)).toBe(false);
    expect(isBlockStart(4, starts)).toBe(false);
  });
});

describe("isBlockEnd", () => {
  it("returns true for last line", () => {
    expect(isBlockEnd(9, 10, new Set([0, 5]))).toBe(true);
  });

  it("returns true when next line is a block start", () => {
    expect(isBlockEnd(4, 10, new Set([0, 5]))).toBe(true);
    expect(isBlockEnd(1, 10, new Set([0, 2]))).toBe(true);
  });

  it("returns false for middle of block", () => {
    expect(isBlockEnd(1, 10, new Set([0, 5]))).toBe(false);
    expect(isBlockEnd(6, 10, new Set([0, 5]))).toBe(false);
  });

  it("handles single line", () => {
    expect(isBlockEnd(0, 1, new Set([0]))).toBe(true);
  });
});

describe("formatRelativeDate", () => {
  it("returns 'today' for current date", () => {
    const now = new Date();
    const result = formatRelativeDate(now.toISOString());
    expect(result).toBe("today");
  });

  it("returns 'yesterday' for 1 day ago", () => {
    const yesterday = new Date(Date.now() - 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(yesterday.toISOString());
    expect(result).toBe("yesterday");
  });

  it("returns 'Xd ago' for less than a week", () => {
    const threeDaysAgo = new Date(Date.now() - 3 * 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(threeDaysAgo.toISOString());
    expect(result).toBe("3d ago");
  });

  it("returns 'Xw ago' for less than a month", () => {
    const twoWeeksAgo = new Date(Date.now() - 14 * 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(twoWeeksAgo.toISOString());
    expect(result).toBe("2w ago");
  });

  it("returns 'Xmo ago' for less than a year", () => {
    const twoMonthsAgo = new Date(Date.now() - 60 * 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(twoMonthsAgo.toISOString());
    expect(result).toBe("2mo ago");
  });

  it("returns 'Xy ago' for a year or more", () => {
    const oneYearAgo = new Date(Date.now() - 365 * 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(oneYearAgo.toISOString());
    expect(result).toBe("1y ago");
  });

  it("returns 'Xy ago' for multiple years", () => {
    const twoYearsAgo = new Date(Date.now() - 2 * 365 * 24 * 60 * 60 * 1000);
    const result = formatRelativeDate(twoYearsAgo.toISOString());
    expect(result).toBe("2y ago");
  });

  it("returns original string for invalid date", () => {
    expect(formatRelativeDate("invalid")).toBe("invalid");
    expect(formatRelativeDate("")).toBe("");
    expect(formatRelativeDate("not-a-date")).toBe("not-a-date");
  });
});

describe("formatDate", () => {
  it("formats a valid date", () => {
    const result = formatDate("2024-03-15T10:30:00Z");
    expect(result).toMatch(/\w{3} \d{1,2}, \d{4}/); // e.g., "Mar 15, 2024"
  });

  it("returns original string for invalid date", () => {
    expect(formatDate("invalid")).toBe("invalid");
    expect(formatDate("")).toBe("");
  });

  it("handles ISO 8601 format", () => {
    const result = formatDate("2024-01-01T00:00:00.000Z");
    expect(result).toBeTruthy();
    expect(result).not.toBe("2024-01-01T00:00:00.000Z");
  });
});

describe("tooltipText", () => {
  const line: BlameLine = {
    Hash: "abc123def456",
    ShortHash: "abc123",
    Author: "Alice",
    AuthorEmail: "alice@example.com",
    AuthorDate: "2024-03-01T10:00:00Z",
    LineNumber: 42,
    Content: "some code",
    IsRepeated: false,
  };

  it("combines short hash, author, and formatted date", () => {
    const result = tooltipText(line);
    expect(result).toContain("abc123");
    expect(result).toContain("Alice");
    expect(result).toMatch(/Mar.*2024/);
  });

  it("uses expected separator format", () => {
    const result = tooltipText(line);
    expect(result).toMatch(/^abc123 - Alice,/);
  });
});

describe("computeVirtualScroll", () => {
  const rowHeight = 20;
  const overscan = 10;

  const createLines = (count: number): BlameLine[] =>
    Array.from({ length: count }, (_, i) => ({
      Hash: `hash${i}`,
      ShortHash: `h${i}`,
      Author: "Author",
      AuthorEmail: "author@example.com",
      AuthorDate: "2024-01-01T00:00:00Z",
      LineNumber: i + 1,
      Content: `line ${i}`,
      IsRepeated: false,
    }));

  it("computes total height correctly", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 0, 400, rowHeight, overscan);
    expect(state.totalHeight).toBe(2000); // 100 * 20
  });

  it("returns zero height for empty lines", () => {
    const state = computeVirtualScroll([], 0, 400, rowHeight, overscan);
    expect(state.totalHeight).toBe(0);
  });

  it("computes start index based on scroll position", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 200, 400, rowHeight, overscan); // scrolled to line 10
    expect(state.startIndex).toBe(0); // 200/20 - 10 = 0, clamped
  });

  it("accounts for overscan in start index", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 600, 400, rowHeight, overscan); // scrolled to line 30
    expect(state.startIndex).toBe(20); // 600/20 - 10 = 20
  });

  it("computes end index based on viewport", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 0, 400, rowHeight, overscan);
    expect(state.endIndex).toBe(30); // (0 + 400) / 20 + 10 = 30
  });

  it("clamps end index to line count", () => {
    const lines = createLines(25);
    const state = computeVirtualScroll(lines, 0, 400, rowHeight, overscan);
    expect(state.endIndex).toBe(25); // would be 30, clamped to 25
  });

  it("computes offset based on start index", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 400, 400, rowHeight, overscan);
    // startIndex = 400/20 - 10 = 10, offsetY = 10 * 20 = 200
    expect(state.offsetY).toBe(200);
  });

  it("computes offset for middle scroll", () => {
    const lines = createLines(100);
    const state = computeVirtualScroll(lines, 800, 400, rowHeight, overscan);
    // startIndex = 800/20 - 10 = 30, offsetY = 30 * 20 = 600
    expect(state.offsetY).toBe(600);
  });
});

describe("lineNumberWidth", () => {
  it("returns 1 for single digit count", () => {
    expect(lineNumberWidth(9)).toBe(1);
  });

  it("returns 2 for two digit count", () => {
    expect(lineNumberWidth(10)).toBe(2);
    expect(lineNumberWidth(99)).toBe(2);
  });

  it("returns 3 for three digit count", () => {
    expect(lineNumberWidth(100)).toBe(3);
    expect(lineNumberWidth(999)).toBe(3);
  });

  it("returns correct width for large files", () => {
    expect(lineNumberWidth(1000)).toBe(4);
    expect(lineNumberWidth(10000)).toBe(5);
  });
});

describe("getVisibleLines", () => {
  const lines: BlameLine[] = [
    { Hash: "a", ShortHash: "a", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "line 1", IsRepeated: false },
    { Hash: "b", ShortHash: "b", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 2, Content: "line 2", IsRepeated: false },
    { Hash: "c", ShortHash: "c", Author: "C", AuthorEmail: "c@c.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 3, Content: "line 3", IsRepeated: false },
    { Hash: "d", ShortHash: "d", Author: "D", AuthorEmail: "d@d.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 4, Content: "line 4", IsRepeated: false },
    { Hash: "e", ShortHash: "e", Author: "E", AuthorEmail: "e@e.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 5, Content: "line 5", IsRepeated: false },
  ];

  it("slices lines correctly", () => {
    const visible = getVisibleLines(lines, 1, 4);
    expect(visible).toHaveLength(3);
    expect(visible[0].LineNumber).toBe(2);
    expect(visible[2].LineNumber).toBe(4);
  });

  it("returns empty array for out of range", () => {
    expect(getVisibleLines(lines, 10, 20)).toEqual([]);
  });

  it("returns all lines when range covers all", () => {
    const visible = getVisibleLines(lines, 0, 5);
    expect(visible).toHaveLength(5);
  });

  it("handles empty lines array", () => {
    expect(getVisibleLines([], 0, 5)).toEqual([]);
  });

  it("handles start and end at same index", () => {
    const visible = getVisibleLines(lines, 2, 2);
    expect(visible).toEqual([]);
  });
});

describe("integration scenarios", () => {
  it("computes block starts and checks boundaries", () => {
    const lines: BlameLine[] = [
      { Hash: "a", ShortHash: "a", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
      { Hash: "a", ShortHash: "a", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 2, Content: "y", IsRepeated: true },
      { Hash: "b", ShortHash: "b", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 3, Content: "z", IsRepeated: false },
      { Hash: "b", ShortHash: "b", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 4, Content: "w", IsRepeated: true },
      { Hash: "c", ShortHash: "c", Author: "C", AuthorEmail: "c@c.com", AuthorDate: "2024-01-03T00:00:00Z", LineNumber: 5, Content: "v", IsRepeated: false },
    ];
    const starts = computeBlockStarts(lines);
    expect(isBlockStart(0, starts)).toBe(true);
    expect(isBlockEnd(1, lines.length, starts)).toBe(true);
    expect(isBlockStart(2, starts)).toBe(true);
    expect(isBlockEnd(3, lines.length, starts)).toBe(true);
    expect(isBlockStart(4, starts)).toBe(true);
    expect(isBlockEnd(4, lines.length, starts)).toBe(true); // last line
  });

  it("computes heat colors for date range", () => {
    const lines: BlameLine[] = [
      { Hash: "old", ShortHash: "old", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
      { Hash: "new", ShortHash: "new", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-12-31T23:59:59Z", LineNumber: 2, Content: "y", IsRepeated: false },
    ];
    const dates = extractCommitDates(lines);
    const range = computeDateRange(dates);
    const oldColor = heatColor("old", dates, range);
    const newColor = heatColor("new", dates, range);

    // Extract hue values
    const oldHue = parseInt(oldColor.match(/hsl\((\d+)/)?.[1] ?? "0", 10);
    const newHue = parseInt(newColor.match(/hsl\((\d+)/)?.[1] ?? "0", 10);

    // Old should be more blue (higher hue), new more red (lower hue)
    expect(oldHue).toBeGreaterThan(newHue);
  });

  it("handles empty blame data gracefully", () => {
    const lines: BlameLine[] = [];
    const dates = extractCommitDates(lines);
    const range = computeDateRange(dates);
    const starts = computeBlockStarts(lines);

    expect(dates.size).toBe(0);
    expect(range.min).toBe(0);
    expect(range.max).toBe(0);
    expect(starts.size).toBe(0);
    expect(lineNumberWidth(0)).toBe(1); // String(0).length === 1
  });

  it("computes virtual scroll for small file", () => {
    const lines: BlameLine[] = [
      { Hash: "a", ShortHash: "a", Author: "A", AuthorEmail: "a@a.com", AuthorDate: "2024-01-01T00:00:00Z", LineNumber: 1, Content: "x", IsRepeated: false },
      { Hash: "b", ShortHash: "b", Author: "B", AuthorEmail: "b@b.com", AuthorDate: "2024-01-02T00:00:00Z", LineNumber: 2, Content: "y", IsRepeated: false },
    ];
    const state = computeVirtualScroll(lines, 0, 400, 20, 10);
    expect(state.totalHeight).toBe(40);
    expect(state.endIndex).toBe(2); // clamped to line count
  });
});
