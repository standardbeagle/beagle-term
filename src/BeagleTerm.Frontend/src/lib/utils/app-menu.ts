/**
 * The app menu (≡, top-left of the rail): the window-level acts in one list. It holds Settings, help,
 * the active desktop's Close and Shut down, the update status, what's new, reporting a problem, and the ways of
 * leaving. Before this they were spread over the status bar (⚙ Settings, ⏻ Exit…), the ⋯ menu,
 * Settings › General (Report a problem) and each rail row's own menu.
 *
 * This file only describes the menu, so tests can read it without mounting anything. Nothing here
 * acts. AppMenu.svelte draws it, and the acts belong to the window (App).
 */
import type { UpdateState } from '$lib/stores/update.svelte';
import { POWER_ACTIONS, type PowerActionId } from './power-actions';

export type AppMenuActId =
  | 'settings'
  | 'shortcuts'
  | 'help'
  | 'desktop-close'
  | 'desktop-shutdown'
  | 'update'
  | 'build'
  | 'changelog'
  | 'report'
  | 'feedback'
  | PowerActionId;

export interface AppMenuItem {
  id: AppMenuActId;
  label: string;
  /** One short line: what it does, or what keeps running. */
  detail?: string;
  /** The shortcut, as the keybindings store spells it. */
  keys?: string;
  testId: string;
  /** Ends work, or the session daemon. Drawn in the error colour. */
  destructive?: boolean;
  /** Asked before the act runs. */
  confirm?: string;
  /** Opens outside the window (the docs site). */
  external?: boolean;
  disabled?: boolean;
  /** Drawn in the accent colour: an update waiting on the user. */
  emphasis?: boolean;
}

export interface AppMenuSection {
  id: 'app' | 'desktop' | 'about' | 'leave';
  /** Drawn as the section's heading, and its group's accessible name. */
  label?: string;
  items: AppMenuItem[];
}

export interface AppMenuContext {
  /** The active desktop's name; no desktop, no desktop section. */
  desktopName?: string | null;
  update: UpdateState;
  /** "Development build, today 11:20 AM" (build-status.ts, channelLine); null for a public release. */
  channel?: string | null;
  /** The bound keys for an action, or null when none is bound. */
  keysFor?: (action: 'app:settings' | 'help:toggle' | 'desktop:close') => string | null;
}

export const DOCS_URL = 'https://dev.standardbeagle.com/beagle-term/';

/** Asked before a restart that ends local sessions. */
export const ENDS_SESSIONS_QUESTION = 'Restart now to update?\n\nLocal sessions will end. WSL and SSH sessions keep running.';

/** The update row, by the update lifecycle's phase. Null when this install does not update (dev builds). */
export function updateItem(u: UpdateState): AppMenuItem | null {
  const base = { id: 'update' as const, testId: 'app-menu-update' };
  if (u.manualUpgradeCommand && u.availableVersion) {
    return { ...base, label: 'Copy the upgrade command', detail: `BeagleTerm ${u.availableVersion} is available`, emphasis: true };
  }
  switch (u.phase) {
    case 'available':
      return { ...base, label: `Update to ${u.availableVersion ?? 'the new version'}`, detail: u.error ?? 'download now, restart when you choose', emphasis: true };
    case 'downloading':
      return { ...base, label: `Downloading ${u.progress ?? 0}%`, disabled: true };
    case 'ready':
      return {
        ...base,
        label: 'Restart to update',
        detail: u.endsSessions
          ? (u.availableVersion ? `BeagleTerm ${u.availableVersion} is downloaded` : 'the update is downloaded')
          : `${u.availableVersion ? `BeagleTerm ${u.availableVersion}` : 'the update'} is downloaded; your terminals keep running`,
        emphasis: true,
        ...(u.endsSessions
          ? { destructive: true, confirm: ENDS_SESSIONS_QUESTION }
          : {})
      };
    case 'checking':
      return { ...base, label: 'Checking for updates…', disabled: true };
    case 'error':
      return { ...base, label: 'Check for updates', detail: u.error ?? 'the last check failed' };
    case 'idle':
      return { ...base, label: 'Check for updates', detail: u.lastCheckedAt ? 'up to date' : undefined };
    default:
      return null;
  }
}

/** Whether ≡ carries a dot: an update is waiting on the user. */
export function updateNeedsUser(u: UpdateState): boolean {
  return u.phase === 'available' || u.phase === 'ready' || (!!u.manualUpgradeCommand && !!u.availableVersion);
}

export function buildAppMenu(ctx: AppMenuContext): AppMenuSection[] {
  const keys = (a: 'app:settings' | 'help:toggle' | 'desktop:close') => ctx.keysFor?.(a) ?? undefined;
  const sections: AppMenuSection[] = [
    {
      id: 'app',
      items: [
        { id: 'settings', label: 'Settings…', keys: keys('app:settings'), testId: 'app-menu-settings' },
        { id: 'shortcuts', label: 'Keyboard shortcuts', keys: keys('help:toggle'), testId: 'app-menu-shortcuts' },
        { id: 'help', label: 'Help & docs', detail: 'opens in your browser', external: true, testId: 'app-menu-help' }
      ]
    }
  ];
  if (ctx.desktopName) {
    sections.push({
      id: 'desktop',
      label: ctx.desktopName,
      items: [
        { id: 'desktop-close', label: 'Close desktop', detail: 'keeps running; reopen it from Detached', keys: keys('desktop:close'), testId: 'app-menu-desktop-close' },
        { id: 'desktop-shutdown', label: 'Shut down desktop…', detail: 'ends everything running on it', destructive: true, testId: 'app-menu-desktop-shutdown' }
      ]
    });
  }
  const update = updateItem(ctx.update);
  sections.push({
    id: 'about',
    label: ctx.update.currentVersion ? `BeagleTerm ${ctx.update.currentVersion}` : 'BeagleTerm',
    items: [
      // The status bar chip's panel: the running build, its update state and, when a pipeline says so, what is coming.
      { id: 'build', label: 'Build and updates…', detail: ctx.channel ?? 'what is running and what is coming', testId: 'app-menu-build' },
      ...(update ? [update] : []),
      { id: 'changelog', label: "What's new…", detail: 'recent changes in this build', testId: 'app-menu-changelog' },
      { id: 'report', label: 'Report a problem…', testId: 'app-menu-report' },
      { id: 'feedback', label: 'Send feedback…', testId: 'app-menu-feedback' }
    ]
  });
  sections.push({
    id: 'leave',
    items: POWER_ACTIONS.map((a) => ({
      id: a.id,
      label: a.confirm ? `${a.label}…` : a.label,
      detail: a.description,
      testId: a.testId,
      destructive: !!a.confirm,
      confirm: a.confirm
    }))
  });
  return sections;
}
