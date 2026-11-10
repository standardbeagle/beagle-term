/**
 * Applies a terminal's OSC 52 request under the user's clipboard policy. Pure over small deps so
 * the policy (the part that matters for security) is testable without xterm, the clipboard or a UI.
 *
 * - write: allow -> copy; ask -> copy only if the user agrees; deny -> drop.
 * - read:  allow -> answer with the clipboard; ask -> answer only if the user agrees; deny -> answer
 *   with an empty payload, which is how a terminal says "no data" without leaving the program
 *   waiting for a reply that never comes.
 */
import { encodeOsc52Reply, type ClipboardPolicy, type Osc52Request } from './osc52';

export interface ClipboardConfirm {
  kind: 'read' | 'write';
  /** What would be written; absent for a read, whose content is not shown to the program's asker. */
  text?: string;
}

export interface ClipboardDeps {
  writePolicy: () => ClipboardPolicy;
  readPolicy: () => ClipboardPolicy;
  readClipboard: () => Promise<string>;
  writeClipboard: (text: string) => Promise<void>;
  confirm: (c: ClipboardConfirm) => Promise<boolean>;
  /** Send bytes to the program, as if typed. */
  reply: (data: string) => void;
}

export async function applyOsc52(req: Osc52Request, deps: ClipboardDeps): Promise<void> {
  try {
    if (req.kind === 'write') {
      const policy = deps.writePolicy();
      if (policy === 'deny') return;
      if (policy === 'ask' && !(await deps.confirm({ kind: 'write', text: req.text }))) return;
      await deps.writeClipboard(req.text);
      return;
    }
    const policy = deps.readPolicy();
    const allowed = policy === 'allow' || (policy === 'ask' && (await deps.confirm({ kind: 'read' })));
    deps.reply(encodeOsc52Reply(req.selection, allowed ? await deps.readClipboard() : ''));
  } catch {
    // A clipboard the host refuses (no focus, no permission) must not break the terminal; a read
    // still gets its empty answer so the asking program does not wait on us.
    if (req.kind === 'read') deps.reply(encodeOsc52Reply(req.selection, ''));
  }
}
