/**
 * JSON-RPC 2.0 protocol types for the BeagleTerm Terminal Socket Protocol.
 *
 * All messages use newline-delimited JSON (NDJSON) over Unix domain sockets.
 * Each message is a single line of JSON followed by `\n`.
 */

/** JSON-RPC 2.0 request message. */
export interface JsonRpcRequest {
  jsonrpc: "2.0";
  method: string;
  params?: unknown;
  id?: number | string;
}

/** JSON-RPC 2.0 success response message. */
export interface JsonRpcResponse {
  jsonrpc: "2.0";
  id: number | string;
  result?: unknown;
  error?: JsonRpcError;
}

/** JSON-RPC 2.0 notification message (no id, no response expected). */
export interface JsonRpcNotification {
  jsonrpc: "2.0";
  method: string;
  params?: unknown;
}

/** JSON-RPC 2.0 error object. */
export interface JsonRpcError {
  code: number;
  message: string;
  data?: unknown;
}

/**
 * Union type for any incoming JSON-RPC message from the server.
 * Could be a response (has id) or a notification (has method, no id).
 */
export type JsonRpcMessage = JsonRpcResponse | JsonRpcNotification;

/** Standard JSON-RPC 2.0 error codes. */
export const ErrorCodes = {
  /** Invalid JSON was received. */
  ParseError: -32700,
  /** The JSON sent is not a valid request object. */
  InvalidRequest: -32600,
  /** The method does not exist or is not available. */
  MethodNotFound: -32601,
  /** Invalid method parameters. */
  InvalidParams: -32602,
  /** Internal JSON-RPC error. */
  InternalError: -32603,
  /** Authentication is required before calling this method. */
  AuthRequired: -32000,
  /** Authentication failed (invalid key). */
  AuthFailed: -32001,
} as const;

/**
 * Creates a JSON-RPC 2.0 request object.
 *
 * @param method - The RPC method name.
 * @param params - Optional parameters for the method.
 * @param id - The request ID for correlating responses.
 */
export function createRequest(method: string, params?: unknown, id?: number | string): JsonRpcRequest {
  const request: JsonRpcRequest = { jsonrpc: "2.0", method };
  if (params !== undefined) {
    request.params = params;
  }
  if (id !== undefined) {
    request.id = id;
  }
  return request;
}

/**
 * Serializes a JSON-RPC request as a newline-delimited JSON string.
 *
 * @param request - The request to serialize.
 * @returns A JSON string terminated with `\n`.
 */
export function serializeRequest(request: JsonRpcRequest): string {
  return JSON.stringify(request) + "\n";
}

/**
 * Determines if a parsed JSON-RPC message is a response (has an `id` field).
 */
export function isResponse(msg: JsonRpcMessage): msg is JsonRpcResponse {
  return "id" in msg;
}

/**
 * Determines if a parsed JSON-RPC message is a notification (has a `method` field, no `id`).
 */
export function isNotification(msg: JsonRpcMessage): msg is JsonRpcNotification {
  return "method" in msg && !("id" in msg);
}

/**
 * Parses a line of JSON into a JSON-RPC message.
 * Returns `null` if the line is empty or not valid JSON.
 *
 * @param line - A single line of text from the socket.
 */
export function parseMessage(line: string): JsonRpcMessage | null {
  const trimmed = line.trim();
  if (trimmed.length === 0) {
    return null;
  }
  try {
    const parsed = JSON.parse(trimmed) as Record<string, unknown>;
    if (parsed.jsonrpc !== "2.0") {
      return null;
    }
    return parsed as unknown as JsonRpcMessage;
  } catch {
    return null;
  }
}
