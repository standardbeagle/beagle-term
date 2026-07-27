import { ErrorCodes, type JsonRpcError } from "./jsonrpc.js";

/**
 * Error thrown when a JSON-RPC method returns an error response.
 *
 * Contains the numeric error code from the server and optional
 * structured data attached to the error.
 */
export class TerminalError extends Error {
  /** JSON-RPC error code. See {@link ErrorCodes} for known values. */
  readonly code: number;

  /** Optional structured data from the error response. */
  readonly data?: unknown;

  constructor(code: number, message: string, data?: unknown) {
    super(message);
    this.name = "TerminalError";
    this.code = code;
    this.data = data;
  }

  /**
   * Creates a TerminalError from a JSON-RPC error object.
   */
  static fromJsonRpcError(error: JsonRpcError): TerminalError {
    return new TerminalError(error.code, error.message, error.data);
  }
}

/**
 * Error thrown when the connection to the terminal socket is lost unexpectedly.
 */
export class ConnectionError extends Error {
  constructor(message: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "ConnectionError";
  }
}

/**
 * Error thrown when required environment variables are missing.
 */
export class ConfigError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "ConfigError";
  }
}

/**
 * Human-readable label for a known error code, or the numeric code itself.
 */
export function errorCodeLabel(code: number): string {
  for (const [key, value] of Object.entries(ErrorCodes)) {
    if (value === code) {
      return key;
    }
  }
  return String(code);
}
