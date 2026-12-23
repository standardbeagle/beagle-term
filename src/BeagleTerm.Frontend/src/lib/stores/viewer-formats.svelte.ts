/**
 * How this window's user reads dates and times: the system's locale, zone and clock, or the choices made in Settings →
 * General → Dates and times. The window formats by it (utils/formats.svelte.ts), and every host is told (`formats:report`),
 * because text made there — bctl, a program in a terminal, a phone notice — is read by the same person. Which window
 * counts when there are several is the host's rule (ViewerFormatsBook.cs): the one last used, so a report says how long ago
 * that was. Only a key, a click or the window gaining focus is a use: one left focused on another computer is not in use.
 */
import { contributePreference } from './preferences.svelte';
import { onConnectionChange, send } from './messages';
import { resolveFormats, sameFormats, useFormats, viewerFormats, type HourCycle } from '$lib/utils/formats.svelte';

const SECTION = 'Dates and times';

export const CLOCK_CHOICES = [
  { value: 'system', label: 'System' },
  { value: 'h12', label: '12-hour' },
  { value: 'h23', label: '24-hour' },
] as const satisfies readonly { value: HourCycle | 'system'; label: string }[];

export const formatLocale = contributePreference({
  id: 'formats.locale', section: SECTION, shownOn: 'general', title: 'Date and number format', type: 'string',
  description: 'The language and region dates and numbers are written for, such as en-GB. Empty: the system\'s.',
  default: '', maxLength: 64,
});
export const formatTimeZone = contributePreference({
  id: 'formats.timeZone', section: SECTION, shownOn: 'general', title: 'Time zone', type: 'string',
  description: 'The zone times are shown in, such as Europe/Paris. Empty: the system\'s.',
  default: '', maxLength: 64,
});
export const formatClock = contributePreference({
  id: 'formats.clock', section: SECTION, shownOn: 'general', title: 'Clock', type: 'enum',
  description: '12-hour or 24-hour times.',
  default: 'system', values: CLOCK_CHOICES,
});

/** A window in use says so again this often at most: enough to notice the user moved to another computer. */
const USED_EVERY_MS = 5 * 60_000;

export function createViewerFormatsStore(now: () => number = Date.now) {
  let stops: Array<() => void> = [];
  /** Tells this page's reports from another's on the same backend. */
  const page = Math.random().toString(36).slice(2);
  let usedAt: number | null = null;
  /** When the hosts were last told of a use. */
  let toldAt = -Infinity;

  function resolve() {
    const clock = formatClock.value;
    return resolveFormats({
      locale: formatLocale.value, timeZone: formatTimeZone.value, hourCycle: clock === 'system' ? '' : clock,
    });
  }

  function report() {
    toldAt = usedAt === null ? -Infinity : now();
    send('formats:report', { ...viewerFormats(), page, ...(usedAt === null ? {} : { usedAgoMs: Math.max(0, now() - usedAt) }) });
  }

  /** The system may have changed since (travel, its settings): nothing tells a page, so it looks when it is used. */
  function look() {
    const next = resolve();
    const changed = !sameFormats(next, viewerFormats());
    useFormats(next);
    return changed;
  }

  const onChange = () => { if (look()) report(); };
  const onVisible = () => { if (document.visibilityState === 'visible') onChange(); };
  const onInput = () => {
    usedAt = now();
    if (look() || usedAt - toldAt >= USED_EVERY_MS) report();
  };
  const onFocus = () => { toldAt = -Infinity; onInput(); };

  return {
    start() {
      if (stops.length) return;
      useFormats(resolve());
      window.addEventListener('focus', onFocus);
      window.addEventListener('languagechange', onChange);
      document.addEventListener('visibilitychange', onVisible);
      window.addEventListener('pointerdown', onInput, { capture: true, passive: true });
      window.addEventListener('keydown', onInput, { capture: true, passive: true });
      stops = [
        () => window.removeEventListener('focus', onFocus),
        () => window.removeEventListener('languagechange', onChange),
        () => document.removeEventListener('visibilitychange', onVisible),
        () => window.removeEventListener('pointerdown', onInput, { capture: true }),
        () => window.removeEventListener('keydown', onInput, { capture: true }),
        // A choice in Settings (or its stored value arriving).
        $effect.root(() => {
          $effect(() => {
            const next = resolve();
            if (sameFormats(next, viewerFormats())) return;
            useFormats(next);
            report();
          });
        }),
        // A backend that came back has a new relay that was told nothing.
        onConnectionChange((change) => { if (change.status === 'connected') report(); }),
      ];
      report();
    },
    stop() {
      for (const s of stops) s();
      stops = [];
      usedAt = null;
      toldAt = -Infinity;
    },
  };
}

export const viewerFormatsStore = createViewerFormatsStore();
