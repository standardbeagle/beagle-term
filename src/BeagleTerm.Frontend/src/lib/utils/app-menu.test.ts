import { describe, it, expect } from 'vitest';
import { buildAppMenu, updateItem, updateNeedsUser } from './app-menu';
import type { UpdateState } from '$lib/stores/update.svelte';

const idle: UpdateState = { phase: 'idle', currentVersion: '1.4.1' };
const keysFor = (a: string) => ({ 'app:settings': 'Ctrl+,', 'help:toggle': 'F1', 'desktop:close': 'Ctrl+W' } as Record<string, string>)[a] ?? null;

describe('buildAppMenu', () => {
  it('holds every window-level act, in the agreed order', () => {
    const ids = buildAppMenu({ desktopName: 'Desktop 1', update: idle, keysFor }).flatMap((s) => s.items.map((i) => i.id));
    expect(ids).toEqual([
      'settings', 'shortcuts', 'help',
      'desktop-close', 'desktop-shutdown',
      'build', 'update', 'changelog', 'report', 'feedback',
      'reload', 'exit', 'close-all'
    ]);
  });

  it('keeps the test ids the old Exit… menu had, so its acts stay addressable', () => {
    const leave = buildAppMenu({ update: idle }).find((s) => s.id === 'leave')!;
    expect(leave.items.map((i) => i.testId)).toEqual(['app-reload', 'app-exit', 'app-close-all']);
  });

  it('shows the bound shortcuts', () => {
    const items = buildAppMenu({ desktopName: 'D', update: idle, keysFor }).flatMap((s) => s.items);
    expect(items.find((i) => i.id === 'settings')?.keys).toBe('Ctrl+,');
    expect(items.find((i) => i.id === 'shortcuts')?.keys).toBe('F1');
    expect(items.find((i) => i.id === 'desktop-close')?.keys).toBe('Ctrl+W');
  });

  it('names the desktop it acts on, and drops the section when there is none', () => {
    expect(buildAppMenu({ desktopName: 'build', update: idle }).find((s) => s.id === 'desktop')?.label).toBe('build');
    expect(buildAppMenu({ desktopName: null, update: idle }).some((s) => s.id === 'desktop')).toBe(false);
  });

  it('asks before Close all only, and marks the acts that end work', () => {
    const items = buildAppMenu({ desktopName: 'D', update: idle }).flatMap((s) => s.items);
    expect(items.filter((i) => i.confirm).map((i) => i.id)).toEqual(['close-all']);
    expect(items.filter((i) => i.destructive).map((i) => i.id)).toEqual(['desktop-shutdown', 'close-all']);
  });

  it('heads the about section with the running version', () => {
    expect(buildAppMenu({ update: idle }).find((s) => s.id === 'about')?.label).toBe('BeagleTerm 1.4.1');
    expect(buildAppMenu({ update: { phase: 'disabled', currentVersion: '' } }).find((s) => s.id === 'about')?.label).toBe('BeagleTerm');
  });
});

describe('the build item', () => {
  it('names a development build', () => {
    const detail = (channel?: string) =>
      buildAppMenu({ update: idle, channel }).flatMap((s) => s.items).find((i) => i.id === 'build')?.detail;
    expect(detail('Development build, today 11:20 AM')).toBe('Development build, today 11:20 AM');
    expect(detail()).toBe('what is running and what is coming');
  });
});

describe("the what's new item", () => {
  it('is there whether or not this install updates itself', () => {
    const about = (update: UpdateState) => buildAppMenu({ update }).find((s) => s.id === 'about')!.items;
    for (const update of [idle, { phase: 'disabled', currentVersion: '' } as UpdateState])
      expect(about(update).find((i) => i.id === 'changelog')).toMatchObject({ label: "What's new…", testId: 'app-menu-changelog' });
  });
});

describe('updateItem', () => {
  it('follows the update lifecycle', () => {
    expect(updateItem({ phase: 'disabled', currentVersion: '' })).toBeNull();
    expect(updateItem(idle)?.label).toBe('Check for updates');
    expect(updateItem({ ...idle, lastCheckedAt: '2026-12-01' })?.detail).toBe('up to date');
    expect(updateItem({ ...idle, phase: 'checking' })?.disabled).toBe(true);
    expect(updateItem({ ...idle, phase: 'available', availableVersion: '1.4.2' })?.label).toBe('Update to 1.4.2');
    expect(updateItem({ ...idle, phase: 'downloading', progress: 40 })).toMatchObject({ label: 'Downloading 40%', disabled: true });
    expect(updateItem({ ...idle, phase: 'error', error: 'The proxy p:1 refused.' })?.detail).toBe('The proxy p:1 refused.');
    expect(updateItem({ ...idle, phase: 'available', error: 'The download failed.' })?.detail).toBe('The download failed.');
    const kept = updateItem({ ...idle, phase: 'ready', availableVersion: '1.4.2' })!;
    expect(kept).toMatchObject({ label: 'Restart to update', detail: 'BeagleTerm 1.4.2 is downloaded; your terminals keep running' });
    expect(kept.confirm).toBeUndefined();
    const ready = updateItem({ ...idle, phase: 'ready', availableVersion: '1.4.2', endsSessions: true })!;
    expect(ready.label).toBe('Restart to update');
    expect(ready.confirm).toMatch(/Local sessions will end/);
  });

  it('offers the command on an install that cannot update itself', () => {
    const u = { ...idle, phase: 'available' as const, availableVersion: '1.4.2', manualUpgradeCommand: 'curl … | sh' };
    expect(updateItem(u)?.label).toBe('Copy the upgrade command');
    expect(updateNeedsUser(u)).toBe(true);
  });

  it('dots ≡ only while an update waits on the user', () => {
    expect(updateNeedsUser(idle)).toBe(false);
    expect(updateNeedsUser({ ...idle, phase: 'downloading' })).toBe(false);
    expect(updateNeedsUser({ ...idle, phase: 'available', availableVersion: '2' })).toBe(true);
    expect(updateNeedsUser({ ...idle, phase: 'ready' })).toBe(true);
  });
});
