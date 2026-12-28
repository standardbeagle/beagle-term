import { shownOn, wouldPlaceOn } from './show-terminal';

/** Where "Open its terminal" goes, as a sentence; null when the window cannot say. */
export function whereOpens(processId: string): string | null {
  const on = shownOn(processId);
  if (on) return `It is on ${on}.`;
  const place = wouldPlaceOn(processId);
  return place ? `Opens on ${place}.` : null;
}
