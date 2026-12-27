/**
 * The browser profiles in the leader's tree (leader/tree.ts): one key each, and the system's default. App.svelte collects
 * this file. The profiles are the backend's answer, asked for on every connection; with none there is no group.
 */
import { contributeLeaderGroup, type LeaderLeafSpec } from '$lib/leader/tree';
import { browserProfile, browserProfiles, profileLabel } from '$lib/stores/browser-profile.svelte';
import { browserOpenPagesIn } from '$lib/stores/browser-preferences.svelte';
import { onConnectionChange } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';

function choose(value: string, label: string): void {
  browserProfile.set(value);
  const inPanel = browserOpenPagesIn.value === 'panel';
  notificationStore.showToast(`${inPanel ? 'Sign-in pages' : 'Web pages'} now open in ${label}`,
    inPanel ? 'Other pages open in a BeagleTerm panel, as Settings > General > Browser says.' : '', 'info');
}

let leave: (() => void) | null = null;

/** Puts the profiles known now in the tree, in place of the ones before. */
export function offerProfiles(): void {
  leave?.();
  leave = null;
  const { list } = browserProfiles;
  if (!list.length) return;
  const items: LeaderLeafSpec[] = [
    { id: 'browser:default', label: 'System default', detail: 'Web pages open in the default browser', mnemonic: 'ds', seed: 0.5,
      run: () => choose('', 'the default browser') },
    ...list.map((p) => ({
      id: `browser:${p.value}`, label: profileLabel(p), detail: 'Web and sign-in pages open in this profile',
      mnemonic: p.name.toLowerCase().replace(/[^a-z]/g, '').slice(0, 3), seed: 0.5, run: () => choose(p.value, profileLabel(p)),
    })),
  ];
  leave = contributeLeaderGroup({ id: 'browser', label: 'browser', mnemonic: 'bw', items });
}

browserProfiles.onChange(offerProfiles);
onConnectionChange(({ status }) => { if (status === 'connected') void browserProfiles.refresh(); });
