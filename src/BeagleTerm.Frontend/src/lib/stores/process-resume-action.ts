/**
 * The one "resume what ended" action for an exited terminal tile, shared by the tile's header, the
 * bar across its pane and its row in the rail — so the three never disagree about whether it can be
 * resumed or what resuming runs (desktopStore.endedTileResume / resumeEndedTile).
 */
import { desktopStore } from '$lib/stores/desktop.svelte';

export interface ResumeAction {
  run: () => void;
  /** The button's word. */
  label: string;
  /** What it runs, and where, for a tooltip. */
  title: string;
}

export function resumeActionFor(desktopId: string, processId: string): ResumeAction | null {
  const plan = desktopStore.endedTileResume(desktopId, processId);
  if (!plan) return null;
  const line = plan.argv.join(' ');
  return {
    run: () => { desktopStore.resumeEndedTile(desktopId, processId); },
    label: 'Resume',
    title: `Resume its conversation here — runs ${line}${plan.cwd ? ` in ${plan.cwd}` : ''}`
  };
}
