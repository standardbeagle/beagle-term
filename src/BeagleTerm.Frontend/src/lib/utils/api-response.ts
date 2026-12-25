import { count } from '$lib/utils/formats.svelte';

export interface HeaderEntry {
  name: string;
  value: string;
}

export interface RequestData {
  Method: string;
  Uri: string;
  Headers: Record<string, string>;
  Body: string | null;
  ContentType: string | null;
}

export interface TimingData {
  Total: number;
  ServerProcessing: number;
  ContentDownload: number;
}

export interface ResponseData {
  StatusCode: number;
  StatusDescription: string | null;
  Headers: Record<string, string>;
  Body: unknown;
  RawBody: string | null;
  ContentType: string | null;
  ContentLength: number | null;
}

export interface TimingSegments {
  serverPct: number;
  downloadPct: number;
  otherPct: number;
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/**
 * Extract request data from widget data, returning null if absent — or if it is not an object.
 * A table-shaped conversion hands the request over as its record's `ToString()` text, and reading
 * `.Method.toUpperCase()` off a string threw, taking the whole widget down with it.
 */
export function extractRequest(
  data: Record<string, unknown>,
): RequestData | null {
  const req = data.Request;
  if (!isRecord(req) || typeof req.Method !== "string") return null;
  return {
    Method: req.Method,
    Uri: typeof req.Uri === "string" ? req.Uri : "",
    Headers: isRecord(req.Headers) ? (req.Headers as Record<string, string>) : {},
    Body: typeof req.Body === "string" ? req.Body : null,
    ContentType: typeof req.ContentType === "string" ? req.ContentType : null,
  };
}

/** Extract response data from widget data with safe defaults. */
export function extractResponse(data: Record<string, unknown>): ResponseData {
  return {
    StatusCode: (data.StatusCode as number) ?? 0,
    StatusDescription: (data.StatusDescription as string | null) ?? null,
    // A cell-shaped conversion sends a dictionary as a list of "[key, value]" strings; reading
    // that as a record listed the headers as "0", "1", ... with the pairs as values.
    Headers: isRecord(data.Headers) ? (data.Headers as Record<string, string>) : {},
    Body: data.Body ?? null,
    RawBody: (data.RawBody as string | null) ?? null,
    ContentType: (data.ContentType as string | null) ?? null,
    ContentLength: (data.ContentLength as number | null) ?? null,
  };
}

/**
 * Extract timing data (milliseconds) from widget data, returning null if absent or not numeric.
 * A timing that arrived as text rendered "NaNms" and a bar of NaN-wide segments.
 */
export function extractTiming(
  data: Record<string, unknown>,
): TimingData | null {
  const t = data.Timing;
  if (!isRecord(t) || typeof t.Total !== "number" || !Number.isFinite(t.Total)) return null;
  const ms = (v: unknown) => (typeof v === "number" && Number.isFinite(v) ? v : 0);
  return { Total: t.Total, ServerProcessing: ms(t.ServerProcessing), ContentDownload: ms(t.ContentDownload) };
}

/** Return a CSS color variable for an HTTP method badge. */
export function methodColor(method: string | null): string {
  if (!method) return "var(--fg-muted)";
  switch (method.toUpperCase()) {
    case "GET":
      return "var(--accent-green, #22c55e)";
    case "POST":
      return "var(--accent-blue, #3b82f6)";
    case "PUT":
      return "#f97316";
    case "PATCH":
      return "var(--accent-yellow, #eab308)";
    case "DELETE":
      return "var(--accent-red, #ef4444)";
    default:
      return "var(--fg-muted)";
  }
}

/** Return a CSS color variable for an HTTP status code badge. */
export function statusColor(code: number): string {
  if (code >= 200 && code < 300) return "var(--accent-green, #22c55e)";
  if (code >= 300 && code < 400) return "var(--accent-yellow, #eab308)";
  if (code >= 400) return "var(--accent-red, #ef4444)";
  return "var(--fg-muted)";
}

/** Convert a headers object to an array of name/value entries. */
export function headersToArray(
  headers: Record<string, string> | undefined,
): HeaderEntry[] {
  if (!headers) return [];
  return Object.entries(headers).map(([name, value]) => ({ name, value }));
}

/** Check whether a string looks like JSON (starts with { or [). */
export function isJsonString(str: string | null): boolean {
  if (!str) return false;
  const trimmed = str.trimStart();
  return trimmed.startsWith("{") || trimmed.startsWith("[");
}

/** Format a response body for display. Objects are pretty-printed as JSON. */
export function formatResponseBody(body: unknown): string {
  if (body === null || body === undefined) return "";
  if (typeof body === "string") return body;
  try {
    return JSON.stringify(body, null, 2);
  } catch {
    return String(body);
  }
}

/** Check whether the response body should be treated as JSON. */
export function isResponseBodyJson(
  contentType: string | null,
  body: unknown,
): boolean {
  return (
    contentType?.includes("json") === true ||
    (typeof body === "object" && body !== null)
  );
}

/** Check whether the request body should be treated as JSON. */
export function isRequestBodyJson(
  contentType: string | null,
  body: string | null,
): boolean {
  return contentType?.includes("json") === true || isJsonString(body);
}

/** Format a request body for display, pretty-printing JSON when detected. */
export function formatRequestBody(
  body: string | null,
  isJson: boolean,
): string {
  if (!body) return "";
  if (isJson) {
    try {
      return JSON.stringify(JSON.parse(body), null, 2);
    } catch {
      return body;
    }
  }
  return body;
}

/** Format a time value in milliseconds for display. */
export function formatTime(ms: number): string {
  if (ms >= 1000) return `${count(ms / 1000, 2)}s`;
  return `${Math.round(ms)}ms`;
}

/** Calculate timing bar segment percentages. Returns null when timing is invalid. */
export function computeTimingSegments(
  timing: TimingData | null,
): TimingSegments | null {
  if (!timing || timing.Total <= 0) return null;
  const serverPct = (timing.ServerProcessing / timing.Total) * 100;
  const downloadPct = (timing.ContentDownload / timing.Total) * 100;
  const otherPct = Math.max(0, 100 - serverPct - downloadPct);
  return { serverPct, downloadPct, otherPct };
}
