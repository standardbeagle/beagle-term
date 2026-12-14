/**
 * What a chat says when an MCP server listed in Settings → Agent tools was not given to its agent: the daemon
 * reports it on `acp:created` as `mcp.withheld` (names and reasons only — never a value).
 */
export interface McpWithheld { name: string; reason: string }

const SECRET_NOT_HELD = 'secret-not-held: ';

function why(reason: string): string {
  if (reason === 'transport-unsupported') return 'this agent cannot reach an http/sse server';
  if (reason.startsWith(SECRET_NOT_HELD)) return `the secret ${reason.slice(SECRET_NOT_HELD.length)} is not available on this host`;
  if (reason === 'secret-conflict') return 'two of its secrets set the same variable';
  return reason;
}

/** One line naming each withheld server and why, or null when every listed server was given. */
export function mcpWithheldNotice(payload: unknown): string | null {
  const mcp = (payload as { mcp?: { withheld?: unknown } } | null)?.mcp;
  const list = Array.isArray(mcp?.withheld) ? (mcp!.withheld as unknown[]) : [];
  const items = list.filter((w): w is McpWithheld =>
    !!w && typeof (w as McpWithheld).name === 'string' && typeof (w as McpWithheld).reason === 'string');
  if (items.length === 0) return null;
  return 'Not given to this agent: ' + items.map((w) => `${w.name} (${why(w.reason)})`).join('; ') + '.';
}
