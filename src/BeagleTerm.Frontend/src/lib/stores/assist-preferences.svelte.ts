/**
 * Help and assist: what the window offers to make PowerShell discoverable — parameter hints as you type, a help card
 * on a command, the X-ray / Grid / Form / Explain actions on results, tips, and the first-run tour. Each one is a
 * switch, and one switch turns them all off (Settings → Commands & widgets → "Help & assist").
 */
import { contributePreference, type Preference } from '$lib/stores/preferences.svelte';

const section = 'Help & assist';

export const assistEnabled = contributePreference({
  id: 'assist.enabled', section, order: 0, title: 'Help and assists',
  description: 'Everything below. Off hides every hint, card, tip and result action at once.',
  type: 'boolean', default: true,
});

export const assistParameterHints = contributePreference({
  id: 'assist.parameterHints', section, order: 1, title: 'Parameter hints',
  description: 'While typing a command, show the parameters it still needs (and a few it takes) beside the command line. Click one to add it.',
  type: 'boolean', default: true,
});

export const assistHoverHelp = contributePreference({
  id: 'assist.hoverHelp', section, order: 2, title: 'Help cards',
  description: 'Hovering a command in a finished block shows its synopsis and examples; clicking an example puts it on the command line.',
  type: 'boolean', default: true,
});

export const assistResultActions = contributePreference({
  id: 'assist.resultActions', section, order: 3, title: 'Result actions',
  description: 'X-ray, Grid, Form and Explain buttons on a finished PowerShell block.',
  type: 'boolean', default: true,
});

export const assistTips = contributePreference({
  id: 'assist.tips', section, order: 4, title: 'Tips',
  description: 'A short tip on an empty desktop, and the keyboard reminders under an empty command line.',
  type: 'boolean', default: true,
});

export const assistTour = contributePreference({
  id: 'assist.tour', section, order: 5, title: 'First-run tour',
  description: 'Offer a short tour of the PowerShell features the first time. It can be started again any time: Go to (Ctrl+Alt+G), type "tour".',
  type: 'boolean', default: true,
});

/** Set once the tour was finished or skipped. Not listed: the tour's own record. */
export const assistTourSeen = contributePreference({
  id: 'assist.tourSeen', section, title: 'Tour seen', description: 'Whether the first-run tour has been shown.',
  type: 'boolean', default: false, shownOn: 'tour',
});

/** An assist is shown when it and the master switch are both on. */
export function assistOn(pref: Preference<boolean>): boolean {
  return assistEnabled.value && pref.value;
}
