/**
 * The window's motion tier — `full` / `calm` / `static` — as the host decided it (MotionTierDecider.cs: battery,
 * power saver, a busy or hot machine, a remote desktop, reduced motion, and the user's Settings → Appearance → Motion).
 * This store only relays: it tells the host the page's two facts (the setting, `prefers-reduced-motion`) and writes the
 * host's answer to the root as `data-motion`, which every indicator styles by. Nothing here decides.
 *
 * Until the host answers (and from a host too old to), there is no `data-motion`: the page looks as it always has, and
 * the CSS still honours `prefers-reduced-motion` on its own.
 */
import { flushSync } from 'svelte';
import { on, onConnectionChange, send } from './messages';

export type MotionTier = 'full' | 'calm' | 'static';
export type MotionPreference = 'auto' | 'always' | 'never';

export function isMotionPreference(value: string | null | undefined): value is MotionPreference {
  return value === 'auto' || value === 'always' || value === 'never';
}

function isTier(value: unknown): value is MotionTier {
  return value === 'full' || value === 'calm' || value === 'static';
}

export function createMotionStore(doc: Document | undefined = typeof document !== 'undefined' ? document : undefined) {
  let tier = $state<MotionTier | null>(null);
  let reasons = $state<string[]>([]);
  let preference: MotionPreference = 'auto';
  let unsubs: Array<() => void> = [];
  let media: MediaQueryList | null = null;

  const reducedMotion = () => media?.matches === true;

  function tell() {
    send('motion:input', { preference, reducedMotion: reducedMotion() });
  }

  function apply(payload: { tier?: unknown; reasons?: unknown }) {
    if (!isTier(payload?.tier)) return;
    tier = payload.tier;
    reasons = Array.isArray(payload.reasons) ? payload.reasons.filter((r): r is string => typeof r === 'string').slice(0, 12) : [];
    if (doc) doc.documentElement.dataset.motion = payload.tier;
    flushSync();
  }

  const onMedia = () => tell();

  return {
    /** Reactive: the host's tier, or null before it has answered. Read as `full` where a decision is needed. */
    get tier(): MotionTier | null {
      return tier;
    },
    /** Reactive: why (for the Settings line that says what Auto chose). */
    get reasons(): string[] {
      return reasons;
    },
    /** True only in the static tier: rings show still state icons. */
    get isStatic(): boolean {
      return tier === 'static';
    },
    /** The user's Motion setting (settingsStore owns its storage): told to the host at once. */
    setPreference(value: MotionPreference) {
      if (value === preference) return;
      preference = value;
      tell();
    },
    apply,
    start() {
      if (unsubs.length) return;
      if (typeof window !== 'undefined' && typeof window.matchMedia === 'function') {
        media = window.matchMedia('(prefers-reduced-motion: reduce)');
        media.addEventListener('change', onMedia);
      }
      unsubs = [
        on<{ tier?: unknown; reasons?: unknown }>('motion:tier', apply),
        // A backend that came back (a restart, a reload of the host) has a new router with no page facts.
        onConnectionChange((change) => { if (change.status === 'connected') tell(); })
      ];
      tell();
    },
    stop() {
      for (const u of unsubs) u();
      unsubs = [];
      media?.removeEventListener('change', onMedia);
      media = null;
    },
    /** Test seam. */
    reset() {
      tier = null;
      reasons = [];
      preference = 'auto';
      if (doc) delete doc.documentElement.dataset.motion;
    }
  };
}

export const motion = createMotionStore();
