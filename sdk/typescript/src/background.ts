import type { TerminalClient } from "./client.js";

/**
 * Start a background process via the terminal socket.
 *
 * The process runs detached from the current PTY session, managed
 * by the host application.
 *
 * @param client - The connected TerminalClient.
 * @param command - The command to execute.
 * @param args - Optional array of arguments.
 * @param cwd - Optional working directory for the process.
 * @returns The request ID assigned to this background process.
 */
export async function startBackground(
  client: TerminalClient,
  command: string,
  args?: string[],
  cwd?: string,
): Promise<string> {
  const params: { command: string; args?: string[]; cwd?: string } = { command };
  if (args !== undefined) {
    params.args = args;
  }
  if (cwd !== undefined) {
    params.cwd = cwd;
  }
  const result = (await client.request("background.start", params)) as { requestId: string };
  return result.requestId;
}
