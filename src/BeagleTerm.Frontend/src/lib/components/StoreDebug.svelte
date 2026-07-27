<script lang="ts">
  import { desktopStore } from '$lib/stores/desktop.svelte';

  const count = $derived(desktopStore.desktops.length);
  const activeId = $derived(desktopStore.activeDesktopId);
  const desktopIds = $derived(desktopStore.desktops.map(d => d.id).join(','));
</script>

<div id="store-debug" data-count={count} data-active-id={activeId} data-desktop-ids={desktopIds}>
</div>
