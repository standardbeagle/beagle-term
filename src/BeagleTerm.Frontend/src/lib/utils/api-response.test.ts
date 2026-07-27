import { describe, it, expect } from "vitest";
import {
  extractRequest,
  extractResponse,
  extractTiming,
  methodColor,
  statusColor,
  headersToArray,
  isJsonString,
  formatResponseBody,
  isResponseBodyJson,
  isRequestBodyJson,
  formatRequestBody,
  formatTime,
  computeTimingSegments,
} from "./api-response";

describe("extractRequest", () => {
  it("returns RequestData when present", () => {
    const req = {
      Method: "GET",
      Uri: "https://example.com",
      Headers: {},
      Body: null,
      ContentType: null,
    };
    expect(extractRequest({ Request: req })).toEqual(req);
  });

  it("returns null when Request is missing", () => {
    expect(extractRequest({})).toBeNull();
  });

  it("returns null when Request is undefined", () => {
    expect(extractRequest({ Request: undefined })).toBeNull();
  });
});

describe("extractResponse", () => {
  it("extracts all response fields", () => {
    const data = {
      StatusCode: 200,
      StatusDescription: "OK",
      Headers: { "Content-Type": "application/json" },
      Body: { key: "value" },
      RawBody: '{"key":"value"}',
      ContentType: "application/json",
      ContentLength: 15,
    };
    expect(extractResponse(data)).toEqual({
      StatusCode: 200,
      StatusDescription: "OK",
      Headers: { "Content-Type": "application/json" },
      Body: { key: "value" },
      RawBody: '{"key":"value"}',
      ContentType: "application/json",
      ContentLength: 15,
    });
  });

  it("defaults missing fields to safe values", () => {
    const result = extractResponse({});
    expect(result.StatusCode).toBe(0);
    expect(result.StatusDescription).toBeNull();
    expect(result.Headers).toEqual({});
    expect(result.Body).toBeNull();
    expect(result.RawBody).toBeNull();
    expect(result.ContentType).toBeNull();
    expect(result.ContentLength).toBeNull();
  });

  it("defaults Body null when missing", () => {
    expect(extractResponse({ StatusCode: 404 }).Body).toBeNull();
  });
});

describe("extractTiming", () => {
  it("returns TimingData when present", () => {
    const timing = { Total: 250, ServerProcessing: 180, ContentDownload: 70 };
    expect(extractTiming({ Timing: timing })).toEqual(timing);
  });

  it("returns null when Timing is missing", () => {
    expect(extractTiming({})).toBeNull();
  });

  it("returns null when Timing is undefined", () => {
    expect(extractTiming({ Timing: undefined })).toBeNull();
  });
});

describe("methodColor", () => {
  it("returns green for GET", () => {
    expect(methodColor("GET")).toBe("var(--accent-green, #22c55e)");
  });

  it("returns blue for POST", () => {
    expect(methodColor("POST")).toBe("var(--accent-blue, #3b82f6)");
  });

  it("returns orange for PUT", () => {
    expect(methodColor("PUT")).toBe("#f97316");
  });

  it("returns yellow for PATCH", () => {
    expect(methodColor("PATCH")).toBe("var(--accent-yellow, #eab308)");
  });

  it("returns red for DELETE", () => {
    expect(methodColor("DELETE")).toBe("var(--accent-red, #ef4444)");
  });

  it("returns muted for unknown method", () => {
    expect(methodColor("OPTIONS")).toBe("var(--fg-muted)");
  });

  it("returns muted for null method", () => {
    expect(methodColor(null)).toBe("var(--fg-muted)");
  });

  it("is case-insensitive", () => {
    expect(methodColor("get")).toBe("var(--accent-green, #22c55e)");
    expect(methodColor("Post")).toBe("var(--accent-blue, #3b82f6)");
  });
});

describe("statusColor", () => {
  it("returns green for 200", () => {
    expect(statusColor(200)).toBe("var(--accent-green, #22c55e)");
  });

  it("returns green for 201", () => {
    expect(statusColor(201)).toBe("var(--accent-green, #22c55e)");
  });

  it("returns green for 204", () => {
    expect(statusColor(204)).toBe("var(--accent-green, #22c55e)");
  });

  it("returns green for 299", () => {
    expect(statusColor(299)).toBe("var(--accent-green, #22c55e)");
  });

  it("returns yellow for 301", () => {
    expect(statusColor(301)).toBe("var(--accent-yellow, #eab308)");
  });

  it("returns yellow for 302", () => {
    expect(statusColor(302)).toBe("var(--accent-yellow, #eab308)");
  });

  it("returns yellow for 399", () => {
    expect(statusColor(399)).toBe("var(--accent-yellow, #eab308)");
  });

  it("returns red for 400", () => {
    expect(statusColor(400)).toBe("var(--accent-red, #ef4444)");
  });

  it("returns red for 404", () => {
    expect(statusColor(404)).toBe("var(--accent-red, #ef4444)");
  });

  it("returns red for 500", () => {
    expect(statusColor(500)).toBe("var(--accent-red, #ef4444)");
  });

  it("returns red for 503", () => {
    expect(statusColor(503)).toBe("var(--accent-red, #ef4444)");
  });

  it("returns muted for 0 (no status)", () => {
    expect(statusColor(0)).toBe("var(--fg-muted)");
  });

  it("returns muted for 100-level informational", () => {
    expect(statusColor(100)).toBe("var(--fg-muted)");
  });
});

describe("headersToArray", () => {
  it("converts headers object to array of entries", () => {
    const headers = { "Content-Type": "text/html", "X-Custom": "abc" };
    expect(headersToArray(headers)).toEqual([
      { name: "Content-Type", value: "text/html" },
      { name: "X-Custom", value: "abc" },
    ]);
  });

  it("returns empty array for undefined", () => {
    expect(headersToArray(undefined)).toEqual([]);
  });

  it("returns empty array for empty object", () => {
    expect(headersToArray({})).toEqual([]);
  });

  it("handles single header", () => {
    expect(headersToArray({ Accept: "*/*" })).toEqual([
      { name: "Accept", value: "*/*" },
    ]);
  });
});

describe("isJsonString", () => {
  it("returns true for string starting with {", () => {
    expect(isJsonString('{"key":"value"}')).toBe(true);
  });

  it("returns true for string starting with [", () => {
    expect(isJsonString("[1, 2, 3]")).toBe(true);
  });

  it("returns true with leading whitespace before {", () => {
    expect(isJsonString('  {"key":"value"}')).toBe(true);
  });

  it("returns true with leading whitespace before [", () => {
    expect(isJsonString("  [1]")).toBe(true);
  });

  it("returns false for plain text", () => {
    expect(isJsonString("hello world")).toBe(false);
  });

  it("returns false for null", () => {
    expect(isJsonString(null)).toBe(false);
  });

  it("returns false for empty string", () => {
    expect(isJsonString("")).toBe(false);
  });

  it("returns false for XML", () => {
    expect(isJsonString("<root/>")).toBe(false);
  });
});

describe("formatResponseBody", () => {
  it("returns empty string for null", () => {
    expect(formatResponseBody(null)).toBe("");
  });

  it("returns empty string for undefined", () => {
    expect(formatResponseBody(undefined)).toBe("");
  });

  it("returns string body as-is", () => {
    expect(formatResponseBody("hello")).toBe("hello");
  });

  it("returns empty string body as-is", () => {
    expect(formatResponseBody("")).toBe("");
  });

  it("pretty-prints object body as JSON", () => {
    expect(formatResponseBody({ a: 1 })).toBe('{\n  "a": 1\n}');
  });

  it("pretty-prints array body as JSON", () => {
    expect(formatResponseBody([1, 2])).toBe("[\n  1,\n  2\n]");
  });

  it("pretty-prints nested object", () => {
    const body = { user: { name: "Alice", age: 30 } };
    const expected = JSON.stringify(body, null, 2);
    expect(formatResponseBody(body)).toBe(expected);
  });

  it("converts non-serializable value to string", () => {
    const circular: Record<string, unknown> = {};
    circular.self = circular;
    expect(formatResponseBody(circular)).toBe("[object Object]");
  });
});

describe("isResponseBodyJson", () => {
  it("returns true when content type includes json", () => {
    expect(isResponseBodyJson("application/json", "text")).toBe(true);
  });

  it("returns true when content type includes json with charset", () => {
    expect(isResponseBodyJson("application/json; charset=utf-8", "text")).toBe(
      true,
    );
  });

  it("returns true when body is an object", () => {
    expect(isResponseBodyJson("text/plain", { key: "val" })).toBe(true);
  });

  it("returns true when body is an array", () => {
    expect(isResponseBodyJson(null, [1, 2])).toBe(true);
  });

  it("returns false when content type is not json and body is a string", () => {
    expect(isResponseBodyJson("text/html", "<html></html>")).toBe(false);
  });

  it("returns false when content type is null and body is null", () => {
    expect(isResponseBodyJson(null, null)).toBe(false);
  });

  it("returns false when content type is null and body is a string", () => {
    expect(isResponseBodyJson(null, "plain text")).toBe(false);
  });
});

describe("isRequestBodyJson", () => {
  it("returns true when content type includes json", () => {
    expect(isRequestBodyJson("application/json", "some body")).toBe(true);
  });

  it("returns true when body looks like JSON object", () => {
    expect(isRequestBodyJson("text/plain", '{"key":"val"}')).toBe(true);
  });

  it("returns true when body looks like JSON array", () => {
    expect(isRequestBodyJson(null, "[1,2,3]")).toBe(true);
  });

  it("returns false for plain text body without json content type", () => {
    expect(isRequestBodyJson("text/plain", "hello")).toBe(false);
  });

  it("returns false for null body and null content type", () => {
    expect(isRequestBodyJson(null, null)).toBe(false);
  });
});

describe("formatRequestBody", () => {
  it("returns empty string for null body", () => {
    expect(formatRequestBody(null, false)).toBe("");
  });

  it("returns empty string for empty body", () => {
    expect(formatRequestBody("", false)).toBe("");
  });

  it("returns body as-is when not JSON", () => {
    expect(formatRequestBody("key=value&foo=bar", false)).toBe(
      "key=value&foo=bar",
    );
  });

  it("pretty-prints JSON body when detected as JSON", () => {
    expect(formatRequestBody('{"a":1}', true)).toBe('{\n  "a": 1\n}');
  });

  it("returns body as-is when JSON flag is true but body is invalid JSON", () => {
    expect(formatRequestBody("{invalid json", true)).toBe("{invalid json");
  });

  it("pretty-prints JSON array body", () => {
    expect(formatRequestBody("[1,2,3]", true)).toBe("[\n  1,\n  2,\n  3\n]");
  });
});

describe("formatTime", () => {
  it("formats milliseconds under 1000", () => {
    expect(formatTime(42)).toBe("42ms");
  });

  it("formats zero milliseconds", () => {
    expect(formatTime(0)).toBe("0ms");
  });

  it("rounds fractional milliseconds", () => {
    expect(formatTime(1.7)).toBe("2ms");
  });

  it("formats exactly 1000ms as seconds", () => {
    expect(formatTime(1000)).toBe("1.00s");
  });

  it("formats large values as seconds", () => {
    expect(formatTime(2500)).toBe("2.50s");
  });

  it("formats 999ms as milliseconds", () => {
    expect(formatTime(999)).toBe("999ms");
  });

  it("formats small fractional seconds", () => {
    expect(formatTime(1500)).toBe("1.50s");
  });
});

describe("computeTimingSegments", () => {
  it("returns null for null timing", () => {
    expect(computeTimingSegments(null)).toBeNull();
  });

  it("returns null when Total is zero", () => {
    expect(
      computeTimingSegments({
        Total: 0,
        ServerProcessing: 0,
        ContentDownload: 0,
      }),
    ).toBeNull();
  });

  it("returns null when Total is negative", () => {
    expect(
      computeTimingSegments({
        Total: -1,
        ServerProcessing: 0,
        ContentDownload: 0,
      }),
    ).toBeNull();
  });

  it("calculates percentages correctly", () => {
    const result = computeTimingSegments({
      Total: 100,
      ServerProcessing: 60,
      ContentDownload: 30,
    });
    expect(result).toEqual({ serverPct: 60, downloadPct: 30, otherPct: 10 });
  });

  it("handles timing where server + download equals total", () => {
    const result = computeTimingSegments({
      Total: 200,
      ServerProcessing: 150,
      ContentDownload: 50,
    });
    expect(result).toEqual({ serverPct: 75, downloadPct: 25, otherPct: 0 });
  });

  it("clamps otherPct to zero when server + download exceed total", () => {
    const result = computeTimingSegments({
      Total: 100,
      ServerProcessing: 80,
      ContentDownload: 30,
    });
    expect(result!.otherPct).toBe(0);
  });

  it("handles all time in server processing", () => {
    const result = computeTimingSegments({
      Total: 500,
      ServerProcessing: 500,
      ContentDownload: 0,
    });
    expect(result).toEqual({ serverPct: 100, downloadPct: 0, otherPct: 0 });
  });

  it("handles all time in content download", () => {
    const result = computeTimingSegments({
      Total: 500,
      ServerProcessing: 0,
      ContentDownload: 500,
    });
    expect(result).toEqual({ serverPct: 0, downloadPct: 100, otherPct: 0 });
  });
});

describe("full response data extraction integration", () => {
  const fullData: Record<string, unknown> = {
    Request: {
      Method: "POST",
      Uri: "https://api.example.com/users",
      Headers: {
        "Content-Type": "application/json",
        Authorization: "Bearer token123",
      },
      Body: '{"name":"Alice"}',
      ContentType: "application/json",
    },
    StatusCode: 201,
    StatusDescription: "Created",
    Headers: { "Content-Type": "application/json", Location: "/users/42" },
    Body: { id: 42, name: "Alice" },
    RawBody: '{"id":42,"name":"Alice"}',
    ContentType: "application/json",
    ContentLength: 24,
    Timing: { Total: 350, ServerProcessing: 280, ContentDownload: 50 },
  };

  it("extracts request with correct method", () => {
    const req = extractRequest(fullData);
    expect(req!.Method).toBe("POST");
    expect(req!.Uri).toBe("https://api.example.com/users");
  });

  it("extracts response with correct status", () => {
    const res = extractResponse(fullData);
    expect(res.StatusCode).toBe(201);
    expect(res.StatusDescription).toBe("Created");
  });

  it("assigns correct method color for POST", () => {
    const req = extractRequest(fullData);
    expect(methodColor(req!.Method)).toBe("var(--accent-blue, #3b82f6)");
  });

  it("assigns correct status color for 201", () => {
    const res = extractResponse(fullData);
    expect(statusColor(res.StatusCode)).toBe("var(--accent-green, #22c55e)");
  });

  it("converts request headers to array", () => {
    const req = extractRequest(fullData);
    const headers = headersToArray(req!.Headers);
    expect(headers).toHaveLength(2);
    expect(headers[0]).toEqual({
      name: "Content-Type",
      value: "application/json",
    });
  });

  it("converts response headers to array", () => {
    const res = extractResponse(fullData);
    const headers = headersToArray(res.Headers);
    expect(headers).toHaveLength(2);
    expect(headers.find((h) => h.name === "Location")!.value).toBe("/users/42");
  });

  it("formats response body as pretty JSON", () => {
    const res = extractResponse(fullData);
    expect(formatResponseBody(res.Body)).toBe(
      '{\n  "id": 42,\n  "name": "Alice"\n}',
    );
  });

  it("detects response body as JSON", () => {
    const res = extractResponse(fullData);
    expect(isResponseBodyJson(res.ContentType, res.Body)).toBe(true);
  });

  it("detects request body as JSON", () => {
    const req = extractRequest(fullData);
    expect(isRequestBodyJson(req!.ContentType, req!.Body)).toBe(true);
  });

  it("formats request body as pretty JSON", () => {
    const req = extractRequest(fullData);
    const isJson = isRequestBodyJson(req!.ContentType, req!.Body);
    expect(formatRequestBody(req!.Body, isJson)).toBe(
      '{\n  "name": "Alice"\n}',
    );
  });

  it("computes timing segments", () => {
    const timing = extractTiming(fullData);
    const segments = computeTimingSegments(timing);
    expect(segments!.serverPct).toBe(80);
    expect(segments!.downloadPct).toBeCloseTo(14.29, 1);
    expect(segments!.otherPct).toBeCloseTo(5.71, 1);
  });

  it("formats timing values", () => {
    const timing = extractTiming(fullData);
    expect(formatTime(timing!.Total)).toBe("350ms");
    expect(formatTime(timing!.ServerProcessing)).toBe("280ms");
    expect(formatTime(timing!.ContentDownload)).toBe("50ms");
  });
});

describe("error response scenarios", () => {
  it("handles 404 error response", () => {
    const data = {
      StatusCode: 404,
      StatusDescription: "Not Found",
      Headers: {},
      Body: { error: "Resource not found" },
      RawBody: null,
      ContentType: "application/json",
      ContentLength: null,
    };
    const res = extractResponse(data);
    expect(statusColor(res.StatusCode)).toBe("var(--accent-red, #ef4444)");
    expect(formatResponseBody(res.Body)).toContain("Resource not found");
  });

  it("handles 500 error with plain text body", () => {
    const data = {
      StatusCode: 500,
      StatusDescription: "Internal Server Error",
      Headers: {},
      Body: "Something went wrong",
      RawBody: null,
      ContentType: "text/plain",
      ContentLength: 20,
    };
    const res = extractResponse(data);
    expect(statusColor(res.StatusCode)).toBe("var(--accent-red, #ef4444)");
    expect(isResponseBodyJson(res.ContentType, res.Body)).toBe(false);
    expect(formatResponseBody(res.Body)).toBe("Something went wrong");
  });

  it("handles empty error response with no body", () => {
    const data = {
      StatusCode: 502,
      Headers: {},
      Body: null,
    };
    const res = extractResponse(data);
    expect(statusColor(res.StatusCode)).toBe("var(--accent-red, #ef4444)");
    expect(formatResponseBody(res.Body)).toBe("");
  });
});

describe("minimal/missing data scenarios", () => {
  it("handles completely empty data object", () => {
    const res = extractResponse({});
    expect(res.StatusCode).toBe(0);
    expect(statusColor(res.StatusCode)).toBe("var(--fg-muted)");
    expect(headersToArray(res.Headers)).toEqual([]);
    expect(formatResponseBody(res.Body)).toBe("");
  });

  it("handles response with only status code", () => {
    const res = extractResponse({ StatusCode: 204 });
    expect(res.StatusCode).toBe(204);
    expect(res.StatusDescription).toBeNull();
    expect(res.Body).toBeNull();
    expect(res.ContentType).toBeNull();
  });
});
