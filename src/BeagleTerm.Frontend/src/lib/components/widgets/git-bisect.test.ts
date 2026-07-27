import { describe, it, expect } from "vitest";
import {
  extractBisectState,
  isBisectFound,
  filterCommandEntries,
  computeProgressPercent,
  getActionClass,
  formatLogHash,
} from "./git-bisect";
import type { BisectLogEntry } from "./git-bisect";

describe("extractBisectState", () => {
  it("extracts all fields from complete data", () => {
    const data = {
      IsActive: true,
      Status: "bisecting",
      Current: "abc1234def5678",
      Good: ["aaa1111", "bbb2222"],
      Bad: "ccc3333",
      StepsRemaining: 3,
      FirstBad: null,
      Log: [{ hash: "aaa1111", action: "good", message: "marked good" }],
    };
    const state = extractBisectState(data);
    expect(state.isActive).toBe(true);
    expect(state.status).toBe("bisecting");
    expect(state.current).toBe("abc1234def5678");
    expect(state.good).toEqual(["aaa1111", "bbb2222"]);
    expect(state.bad).toBe("ccc3333");
    expect(state.stepsRemaining).toBe(3);
    expect(state.firstBad).toBeNull();
    expect(state.logEntries).toHaveLength(1);
  });

  it("defaults missing fields to safe values", () => {
    const state = extractBisectState({});
    expect(state.isActive).toBe(false);
    expect(state.status).toBe("inactive");
    expect(state.current).toBeNull();
    expect(state.good).toEqual([]);
    expect(state.bad).toBeNull();
    expect(state.stepsRemaining).toBeNull();
    expect(state.firstBad).toBeNull();
    expect(state.logEntries).toEqual([]);
  });

  it("extracts found state with firstBad commit", () => {
    const data = {
      IsActive: true,
      Status: "found",
      Current: null,
      Good: ["aaa1111"],
      Bad: "bbb2222",
      StepsRemaining: 0,
      FirstBad: "deadbeefcafe1234",
      Log: [],
    };
    const state = extractBisectState(data);
    expect(state.status).toBe("found");
    expect(state.firstBad).toBe("deadbeefcafe1234");
  });
});

describe("isBisectFound", () => {
  it('returns true for "found" status', () => {
    expect(isBisectFound("found")).toBe(true);
  });

  it('returns false for "bisecting" status', () => {
    expect(isBisectFound("bisecting")).toBe(false);
  });

  it('returns false for "inactive" status', () => {
    expect(isBisectFound("inactive")).toBe(false);
  });

  it("returns false for empty string", () => {
    expect(isBisectFound("")).toBe(false);
  });
});

describe("filterCommandEntries", () => {
  it("removes comment entries", () => {
    const entries: BisectLogEntry[] = [
      { hash: "aaa1111", action: "good", message: "good commit" },
      { hash: null, action: "comment", message: "a note" },
      { hash: "bbb2222", action: "bad", message: "bad commit" },
    ];
    const result = filterCommandEntries(entries);
    expect(result).toHaveLength(2);
    expect(result[0].action).toBe("good");
    expect(result[1].action).toBe("bad");
  });

  it("returns all entries when none are comments", () => {
    const entries: BisectLogEntry[] = [
      { hash: "aaa1111", action: "good", message: "" },
      { hash: "bbb2222", action: "skip", message: "" },
    ];
    expect(filterCommandEntries(entries)).toHaveLength(2);
  });

  it("returns empty array for empty input", () => {
    expect(filterCommandEntries([])).toEqual([]);
  });

  it("returns empty array when all entries are comments", () => {
    const entries: BisectLogEntry[] = [
      { hash: null, action: "comment", message: "note 1" },
      { hash: null, action: "comment", message: "note 2" },
    ];
    expect(filterCommandEntries(entries)).toEqual([]);
  });
});

describe("getActionClass", () => {
  it('returns "log-good" for good action', () => {
    expect(getActionClass("good")).toBe("log-good");
  });

  it('returns "log-bad" for bad action', () => {
    expect(getActionClass("bad")).toBe("log-bad");
  });

  it('returns "log-skip" for skip action', () => {
    expect(getActionClass("skip")).toBe("log-skip");
  });

  it('returns "log-other" for unknown action', () => {
    expect(getActionClass("reset")).toBe("log-other");
  });

  it('returns "log-other" for empty string', () => {
    expect(getActionClass("")).toBe("log-other");
  });

  it('returns "log-other" for start action', () => {
    expect(getActionClass("start")).toBe("log-other");
  });
});

describe("computeProgressPercent", () => {
  it("returns 0 when not active", () => {
    expect(computeProgressPercent(5, 3, false)).toBe(0);
  });

  it("returns 0 when stepsRemaining is null", () => {
    expect(computeProgressPercent(2, null, true)).toBe(0);
  });

  it("returns 100 when total steps is zero", () => {
    expect(computeProgressPercent(0, 0, true)).toBe(100);
  });

  it("calculates progress with commands and remaining steps", () => {
    expect(computeProgressPercent(3, 5, true)).toBe(38);
  });

  it("returns 50 at midpoint", () => {
    expect(computeProgressPercent(4, 4, true)).toBe(50);
  });

  it("returns 100 when no steps remain", () => {
    expect(computeProgressPercent(7, 0, true)).toBe(100);
  });

  it("returns 0 when no commands and steps remain", () => {
    expect(computeProgressPercent(0, 5, true)).toBe(0);
  });

  it("rounds fractional percentages", () => {
    expect(computeProgressPercent(1, 2, true)).toBe(33);
  });
});

describe("formatLogHash", () => {
  it("returns null for null hash", () => {
    expect(formatLogHash(null)).toBeNull();
  });

  it("returns short hash unchanged", () => {
    expect(formatLogHash("abc1234")).toBe("abc1234");
  });

  it("returns exactly 8-char hash unchanged", () => {
    expect(formatLogHash("abc12345")).toBe("abc12345");
  });

  it("truncates long hash to 8 characters", () => {
    expect(formatLogHash("abc1234567890def")).toBe("abc12345");
  });

  it("truncates full 40-char SHA to 8 characters", () => {
    const sha = "deadbeefcafe1234567890abcdef0123456789ab";
    expect(formatLogHash(sha)).toBe("deadbeef");
  });

  it("returns empty string unchanged", () => {
    expect(formatLogHash("")).toBeNull();
  });
});

describe("bisect workflow integration", () => {
  it("models a complete bisect session from start to found", () => {
    const data: Record<string, unknown> = {
      IsActive: true,
      Status: "found",
      Current: null,
      Good: ["aaa11111", "bbb22222"],
      Bad: "ccc33333",
      StepsRemaining: 0,
      FirstBad: "deadbeefcafe1234567890",
      Log: [
        { hash: "ccc33333", action: "bad", message: "marked bad" },
        { hash: "aaa11111", action: "good", message: "marked good" },
        { hash: null, action: "comment", message: "bisecting" },
        { hash: "ddd44444", action: "skip", message: "skipped" },
        { hash: "bbb22222", action: "good", message: "marked good" },
      ],
    };

    const state = extractBisectState(data);
    expect(isBisectFound(state.status)).toBe(true);
    expect(state.good).toHaveLength(2);
    expect(state.bad).toBe("ccc33333");

    const commands = filterCommandEntries(state.logEntries);
    expect(commands).toHaveLength(4);

    const progress = computeProgressPercent(
      commands.length,
      state.stepsRemaining,
      state.isActive,
    );
    expect(progress).toBe(100);

    expect(formatLogHash(state.firstBad)).toBe("deadbeef");

    expect(getActionClass(commands[0].action)).toBe("log-bad");
    expect(getActionClass(commands[1].action)).toBe("log-good");
    expect(getActionClass(commands[2].action)).toBe("log-skip");
    expect(getActionClass(commands[3].action)).toBe("log-good");
  });

  it("models an early bisect with steps remaining", () => {
    const data: Record<string, unknown> = {
      IsActive: true,
      Status: "bisecting",
      Current: "abc1234567890def",
      Good: ["aaa11111"],
      Bad: "bbb22222",
      StepsRemaining: 5,
      FirstBad: null,
      Log: [
        { hash: "bbb22222", action: "bad", message: "" },
        { hash: "aaa11111", action: "good", message: "" },
      ],
    };

    const state = extractBisectState(data);
    expect(isBisectFound(state.status)).toBe(false);
    expect(state.current).toBe("abc1234567890def");

    const commands = filterCommandEntries(state.logEntries);
    const progress = computeProgressPercent(
      commands.length,
      state.stepsRemaining,
      state.isActive,
    );
    expect(progress).toBe(29);
    expect(state.firstBad).toBeNull();
  });

  it("models inactive state before bisect starts", () => {
    const state = extractBisectState({});
    expect(isBisectFound(state.status)).toBe(false);
    expect(state.isActive).toBe(false);
    expect(state.good).toEqual([]);
    expect(state.bad).toBeNull();

    const progress = computeProgressPercent(
      0,
      state.stepsRemaining,
      state.isActive,
    );
    expect(progress).toBe(0);
  });
});
