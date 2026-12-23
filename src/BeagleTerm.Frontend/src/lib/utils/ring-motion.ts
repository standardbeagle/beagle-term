/**
 * Why a working ring is not turning, or turns slowly — in words, for the hover card a ring's host shows. Pure: the
 * caller passes the state, whether its agent waits on background work, and the window's motion tier with the host's
 * reasons (motion.svelte.ts, decided by MotionTierDecider.cs).
 *
 * A ring that does not move must say why, or a still ring on a machine with power to spare reads as a broken one: the
 * user cannot tell "the tier holds it" (battery, a busy machine, their own Never) from "nothing is happening".
 */
import type { ActivityState } from './activity-state';

export interface RingMotionFacts {
  state: ActivityState;
  /** Working only for the work its agent's finished turn left running (`phase: 'background'`). */
  background?: boolean;
  tier: 'full' | 'calm' | 'static' | null;
  /** The host's reasons for the tier, in words ("on battery", "machine busy", "never animate"). */
  reasons: readonly string[];
}

const WHERE = 'Settings › Appearance › Motion';

/** The words, or undefined where the ring moves as it should and there is nothing to explain. */
export function ringMotionWords(f: RingMotionFacts): string | undefined {
  if (f.state !== 'working') return undefined;
  const why = f.reasons.length > 0 ? f.reasons.join(', ') : undefined;
  if (f.tier === 'static') return `Still: ${why ?? 'motion is off'} (${WHERE})`;
  if (f.tier === 'calm') return `Lit, not moving: ${why ?? 'motion is calm'} (${WHERE})`;
  if (f.background) return 'Turning slowly: its turn is over, its own background work still runs';
  return undefined;
}
