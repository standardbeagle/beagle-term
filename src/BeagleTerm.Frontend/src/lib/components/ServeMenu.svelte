<!--
  The Serve submenu (docs/features/serve.md), one component for every file-explorer surface: opened from a listing
  row's or a file-tree row's "Serve ▸", or from a listing's own Serve button for the folder it shows. It asks the
  host afresh as it opens (what runs there changes), and starts, finds or opens what the user picks.
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import {
    goToServeTerminal, openServeInBrowser, runningUrl, serveStore, startServe, type ServeEntry, type ServePlace
  } from '$lib/stores/serve.svelte';
  import { serveMenuItems } from '$lib/utils/serve-menu';

  interface Props {
    sessionManagerId: string;
    /** The file or folder, on the session's host. */
    path: string;
    x: number;
    y: number;
    onClose: () => void;
    /** Where a started terminal goes (default: the active desktop, in front). */
    place?: ServePlace;
  }

  let { sessionManagerId, path, x, y, onClose, place = {} }: Props = $props();

  const state = $derived(serveStore.get(sessionManagerId, path));

  const items = $derived.by<ContextMenuItem[]>(() => {
    const detection = state?.status === 'ready' ? state.detection : null;
    return serveMenuItems(state, {
      start: (e: ServeEntry) => { if (detection) startServe(sessionManagerId, detection, e, place); },
      goTo: (e: ServeEntry) => { goToServeTerminal(e); },
      open: (e: ServeEntry) => { if (detection) openServeInBrowser(sessionManagerId, detection, e); },
      canOpen: (e: ServeEntry) => !!detection && runningUrl(detection, e) !== null
    }).map((i) => ({ label: i.label, title: i.title, disabled: i.disabled, testId: i.testId, action: i.run }));
  });

  onMount(() => {
    // Always asked again on open: a menu must not offer to start what is already running.
    void serveStore.ensure(sessionManagerId, path, 0);
  });
</script>

{#key items.length + (state?.status ?? '')}
  <ContextMenu {items} {x} {y} label="Serve" {onClose} />
{/key}
