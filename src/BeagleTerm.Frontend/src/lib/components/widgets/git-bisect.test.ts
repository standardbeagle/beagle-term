import { describe, it, expect } from "vitest";
import {
  extractBisectState,
  getActionClass,
  formatLogHash,
} from "./git-bisect";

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
    expect(state.status).toBe("found");
    expect(state.good).toHaveLength(2);
    expect(state.bad).toBe("ccc33333");

    const actions = state.logEntries.map((e) => getActionClass(e.action));

    expect(formatLogHash(state.firstBad)).toBe("deadbeef");

    expect(actions).toEqual(["log-bad", "log-good", "log-other", "log-skip", "log-good"]);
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
    expect(state.status).toBe("bisecting");
    expect(state.current).toBe("abc1234567890def");

    expect(state.firstBad).toBeNull();
  });

  it("models inactive state before bisect starts", () => {
    const state = extractBisectState({});
    expect(state.status).toBe("inactive");
    expect(state.isActive).toBe(false);
    expect(state.good).toEqual([]);
    expect(state.bad).toBeNull();
  });
});
