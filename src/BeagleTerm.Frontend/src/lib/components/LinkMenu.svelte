<script lang="ts">
  /**
   * The one link menu (link-open.svelte.ts): both places a page can open, the setting's choice first
   * and marked, plus "Copy link address". Mounted once by App; every link surface opens it.
   */
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { linkMenu, openLink, type LinkMenu } from '$lib/stores/link-open.svelte';
  import { defaultOpenTarget } from '$lib/stores/browser-preferences.svelte';
  import type { OpenTarget } from '$lib/stores/browser-open';

  const PLACES: Record<OpenTarget, string> = { panel: 'Open in BeagleTerm browser', system: 'Open in system browser' };

  function shorten(url: string): string {
    return url.length > 72 ? url.slice(0, 69) + '…' : url;
  }

  function itemsFor(m: LinkMenu): ContextMenuItem[] {
    if (m.kind === 'picker') {
      // Choosing a link opens its own menu at the same place, so the choice of browser is still made.
      return m.urls.map((url) => ({
        label: shorten(url),
        title: url,
        keepOpen: true,
        action: () => linkMenu.show(url, m.origin, { x: m.x, y: m.y }, m.returnFocus)
      }));
    }
    const preferred = defaultOpenTarget();
    const order: OpenTarget[] = preferred === 'panel' ? ['panel', 'system'] : ['system', 'panel'];
    return [
      ...order.map((target) => ({
        label: target === preferred ? `${PLACES[target]} (default)` : PLACES[target],
        action: () => { void openLink(m.url, m.origin, target); }
      })),
      {
        label: 'Copy link address',
        action: () => { void navigator.clipboard?.writeText(m.url).catch(() => {}); }
      }
    ];
  }

  const current = $derived(linkMenu.current);
</script>

{#if current}
  {#key current}
    <ContextMenu
      items={itemsFor(current)}
      x={current.x}
      y={current.y}
      label={current.kind === 'picker' ? 'Links on this screen' : current.url}
      onClose={() => linkMenu.close()}
    />
  {/key}
{/if}
