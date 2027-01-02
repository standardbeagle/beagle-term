/** `proof:list`: what each host's finished backlog items show for themselves (docs/features/proof.md). The daemon decides; the window shows it. */

export type ProofKind = 'video' | 'presentation' | 'report' | 'press-release';
/** `missing`: finished, and something that was asked for is not there. */
export type ProofStage = 'open' | 'missing' | 'handedIn' | 'accepted' | 'sentBack';

export interface ProofPiece {
  kind: ProofKind;
  /** Its name on the host; another file has another name. */
  file: string;
  bytes: number;
  /** What it shows, in its agent's words. */
  shows: string;
  commit?: string | null;
  at: string;
  /** How many private names and values were taken out of its text. */
  withheld: number;
  /** Deleted then by the user's rule for old videos. */
  goneAt?: string | null;
}

export interface Proof {
  /** The backlog item's. */
  id: string;
  title: string;
  project: string;
  projectName: string;
  stage: ProofStage;
  missing: ProofKind[];
  pieces: ProofPiece[];
  reasons: Array<{ kind: ProofKind; why: string; at: string }>;
  /** When its agent, the last one, was asked for it: what is older was brought by one before. */
  beganAt?: string;
  changedAt: string;
  finishedAt?: string | null;
  /** What the user said when they sent it back. */
  comment?: string | null;
}

export interface ProofHost {
  hostKey: string;
  label: string;
  result?: { proofs: Proof[]; more: boolean } | null;
  error?: string | null;
  unsupported?: boolean;
}
