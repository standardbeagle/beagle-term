import { parseCommandLine } from './command-line';

export type WorkspaceCommand =
  | { action: 'list' }
  | { action: 'publish'; workspaceId: string; name: string }
  | { action: 'open'; workspaceId: string };

export const WORKSPACE_USAGE =
  'Usage: /workspace list | /workspace publish <id> <name...> | /workspace open <id>  (the host is the one this terminal is on)';

const ID = /^[A-Za-z0-9._:-]{1,128}$/;

/** Null when the input is not `/workspace`; a usage string when it is but cannot run. */
export function parseWorkspaceCommand(input: string): WorkspaceCommand | string | null {
  const trimmed = input.trim();
  if (trimmed !== '/workspace' && !/^\/workspace\s/.test(trimmed)) return null;
  const [action, id, ...rest] = parseCommandLine(trimmed.slice('/workspace'.length).trim());
  if (action === 'list' && !id) return { action: 'list' };
  if (action === 'open' && id && ID.test(id) && rest.length === 0) return { action: 'open', workspaceId: id };
  if (action === 'publish' && id && ID.test(id)) {
    const name = rest.join(' ').trim();
    if (name && name.length <= 120) return { action: 'publish', workspaceId: id, name };
  }
  return WORKSPACE_USAGE;
}
