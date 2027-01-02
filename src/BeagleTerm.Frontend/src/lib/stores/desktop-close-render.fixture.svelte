<script module lang="ts">
  /** The file tree switch of the window: one for every desktop, as `files` in side-panels.svelte.ts. */
  export const view = $state({ fileTree: true });
</script>

<script lang="ts">
  /**
   * Test fixture for desktop-close-render.mounted.svelte.test.ts: the desktops as App.svelte draws them, one element each,
   * hidden unless it is the active one, with its own file tree. All of App.svelte would bring the terminal emulator, which no
   * unit test may load.
   */
  import { desktopStore } from './desktop.svelte';
  import FileTree from '$lib/components/FileTree.svelte';
</script>

{#each desktopStore.desktops as desktop (desktop.id)}
  <div class="desktop-content" class:hidden={desktop.id !== desktopStore.activeDesktopId} data-desktop-id={desktop.id}>
    {#if view.fileTree}
      <div class="filetree-panel"><FileTree sessionManagerId={`sm-${desktop.id}`} rootPath="/home/dev" /></div>
    {/if}
  </div>
{/each}
