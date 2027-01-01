/**
 * The daemon's verdict that an `/acp` agent is signed out (D9), as `acp:signedOut` carries it.
 * The daemon decides (AcpSignIn: the auth-required error, a refused `authenticate`, `authMethods`
 * then a refused `session/new`) and names the command from its agent registry; this only reads the
 * payload defensively and renders. Nothing here re-decides whether an agent is signed out.
 */
export interface AcpSignInMethod {
  id: string;
  name: string;
  description?: string | null;
}

export interface AcpSignIn {
  reason: string;
  agentId: string | null;
  agentName: string;
  /** The registry's verified login command, or null: the card then lists the agent's own methods. */
  loginCommand: string | null;
  methods: AcpSignInMethod[];
  /** The agent's conversation that Retry goes on with, or null for a new one. */
  conversation: string | null;
  /** The daemon's one-sentence text, for a surface that shows only text. */
  message: string;
}

function str(v: unknown): string | null {
  return typeof v === 'string' && v.trim().length > 0 ? v : null;
}

/** Reads an `acp:signedOut` payload; null when it is not one. */
export function readSignIn(payload: unknown): AcpSignIn | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  const methods = Array.isArray(p.methods)
    ? p.methods.flatMap((m): AcpSignInMethod[] => {
        if (!m || typeof m !== 'object') return [];
        const r = m as Record<string, unknown>;
        const id = str(r.id);
        if (!id) return [];
        return [{ id, name: str(r.name) ?? id, description: str(r.description) }];
      })
    : [];
  return {
    reason: str(p.reason) ?? 'auth-required',
    agentId: str(p.agentId),
    agentName: str(p.agentName) ?? 'The agent',
    loginCommand: str(p.loginCommand),
    methods,
    conversation: str(p.conversation),
    message: str(p.message) ?? 'The agent is signed out. Sign it in from a terminal, then Retry.'
  };
}
