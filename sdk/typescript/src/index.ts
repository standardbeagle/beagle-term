/**
 * @beagleterm/sdk — TypeScript SDK for the BeagleTerm Terminal Socket Protocol.
 *
 * Provides a zero-dependency client for communicating with the BeagleTerm
 * terminal host over Unix domain sockets using JSON-RPC 2.0.
 *
 * @example
 * ```ts
 * import { TerminalClient } from "@beagleterm/sdk";
 *
 * const client = await TerminalClient.connect();
 * const info = await client.getSessionInfo();
 * console.log("Connected to session:", info.sessionId);
 *
 * await client.publish("myapp:ready", { version: "1.0" });
 *
 * client.close();
 * ```
 *
 * @packageDocumentation
 */

// Core client
export { TerminalClient, DISCONNECTED_EVENT, type ConnectOptions } from "./client.js";

// JSON-RPC types and helpers
export {
  type JsonRpcRequest,
  type JsonRpcResponse,
  type JsonRpcNotification,
  type JsonRpcError,
  type JsonRpcMessage,
  ErrorCodes,
  createRequest,
  serializeRequest,
  parseMessage,
  isResponse,
  isNotification,
} from "./jsonrpc.js";

// Error types
export { TerminalError, ConnectionError, ConfigError, errorCodeLabel } from "./errors.js";

// Session types
export { type SessionInfo } from "./session.js";

// Iframe module functions
export {
  requestSrcDoc,
  requestSrc,
  releaseIframe,
  postMessageToIframe,
  onIframeMessage,
  type IframeSrcDocParams,
  type IframeSrcParams,
} from "./iframe.js";

// Event module functions
export { publish, subscribe, unsubscribe } from "./events.js";

// Background module functions
export { startBackground } from "./background.js";
