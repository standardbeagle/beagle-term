import type { TerminalClient } from "./client.js";

/**
 * Parameters for an iframe request with `srcdoc` mode.
 */
export interface IframeSrcDocParams {
  mode: "srcdoc";
  content: string;
  title?: string;
}

/**
 * Parameters for an iframe request with `src` (URL) mode.
 */
export interface IframeSrcParams {
  mode: "src";
  url: string;
  title?: string;
}

/**
 * Request an iframe in srcdoc mode, providing inline HTML content.
 *
 * @param client - The connected TerminalClient.
 * @param content - The HTML content for the iframe.
 * @param title - Optional title for the iframe panel.
 */
export async function requestSrcDoc(client: TerminalClient, content: string, title?: string): Promise<void> {
  const params: IframeSrcDocParams = { mode: "srcdoc", content };
  if (title !== undefined) {
    params.title = title;
  }
  await client.request("iframe.request", params);
}

/**
 * Request an iframe in src mode, providing a localhost URL.
 *
 * @param client - The connected TerminalClient.
 * @param url - The localhost URL for the iframe.
 * @param title - Optional title for the iframe panel.
 */
export async function requestSrc(client: TerminalClient, url: string, title?: string): Promise<void> {
  const params: IframeSrcParams = { mode: "src", url };
  if (title !== undefined) {
    params.title = title;
  }
  await client.request("iframe.request", params);
}

/**
 * Release the iframe, returning the terminal to its normal state.
 *
 * @param client - The connected TerminalClient.
 */
export async function releaseIframe(client: TerminalClient): Promise<void> {
  await client.request("iframe.release");
}

/**
 * Send a postMessage to the iframe from the terminal process.
 *
 * @param client - The connected TerminalClient.
 * @param data - The data to send via postMessage.
 */
export async function postMessageToIframe(client: TerminalClient, data: unknown): Promise<void> {
  await client.request("iframe.postMessage", { data });
}

/**
 * Register a handler for messages received from the iframe.
 *
 * The server sends `iframe.message` notifications when the iframe
 * calls `postMessage` back to the terminal process.
 *
 * @param client - The connected TerminalClient.
 * @param handler - Callback invoked with the message data.
 * @returns A function that removes exactly this handler. The handler is registered through
 *   a private unwrapping closure, so `client.off("iframe.message", handler)` cannot find
 *   it — the returned function is the only way to remove it.
 */
export function onIframeMessage(client: TerminalClient, handler: (data: unknown) => void): () => void {
  const wrapper = (params: unknown): void => {
    const p = params as { data?: unknown } | undefined;
    handler(p?.data);
  };
  client.on("iframe.message", wrapper);
  return () => client.off("iframe.message", wrapper);
}
