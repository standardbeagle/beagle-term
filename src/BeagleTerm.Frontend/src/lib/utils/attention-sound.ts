/**
 * A short two-note chime for "something needs you". Synthesised with Web Audio so there is no
 * asset to ship, and best-effort: a window that has not had a user gesture yet, or a host without
 * audio, simply stays silent. Sound is never allowed to break the flow it accompanies.
 */

let context: AudioContext | null = null;
let lastPlayed = -Infinity;
/** Several desktops asking at once is one interruption, not a burst of chimes. */
export const CHIME_MIN_GAP_MS = 1500;

export function playAttentionChime(now: number = Date.now()): void {
  if (now - lastPlayed < CHIME_MIN_GAP_MS) return;
  lastPlayed = now;
  try {
    const Ctor = globalThis.AudioContext;
    if (!Ctor) return;
    context ??= new Ctor();
    const ctx = context;
    if (ctx.state === 'suspended') void ctx.resume().catch(() => {});

    const start = ctx.currentTime;
    for (const [i, hz] of [880, 1318.5].entries()) {
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      const at = start + i * 0.14;
      osc.type = 'sine';
      osc.frequency.value = hz;
      gain.gain.setValueAtTime(0.0001, at);
      gain.gain.exponentialRampToValueAtTime(0.12, at + 0.02);
      gain.gain.exponentialRampToValueAtTime(0.0001, at + 0.22);
      osc.connect(gain).connect(ctx.destination);
      osc.start(at);
      osc.stop(at + 0.24);
    }
  } catch {
    /* no audio: stay silent */
  }
}
