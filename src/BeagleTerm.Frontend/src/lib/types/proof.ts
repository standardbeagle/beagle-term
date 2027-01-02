/** `proof:list`: what each host's finished backlog items show for themselves (docs/features/proof.md). The daemon decides; the window shows it. */

export type ProofKind = 'video' | 'presentation' | 'report' | 'press-release';
/** `missing`: finished, and something that was asked for is not there. */
export type ProofStage = 'open' | 'missing' | 'handedIn' | 'accepted' | 'sentBack';

/** When a kind is asked for. */
export type ProofWish = 'always' | 'when-it-applies' | 'never';
export type ProofWishes = Partial<Record<ProofKind, ProofWish>>;

/** `proof:settings`: what a host asks of finished work, and how much of it it keeps. */
export interface ProofSettings {
  wishes: Record<ProofKind, ProofWish>;
  /** What projects want otherwise. */
  projects: Array<{ key: string; wishes: ProofWishes }>;
  /** Taken out of every text that is handed in. */
  privateNames: string[];
  taskMb: number;
  hostGb: number;
  /** `keep`, `when-full` or a number of days. */
  oldVideos: string;
  usedBytes: number;
  /** Why the host's file does not count as it is written. */
  problem?: string | null;
}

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
