<script lang="ts">
  /**
   * The one link menu (link-open.svelte.ts), mounted once by App; every link surface opens it. What it offers comes
   * from the model the phone's link sheet shares (`link-actions.ts`): for a web address both places a page can open,
   * the setting's choice first and marked, plus "Copy link address"; for a file path a terminal printed, what that
   * terminal can do with it, performed by the terminal.
   */
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { linkMenu, openLink, type LinkMenu, type LinkOrigin, type PathMenuContext } from '$lib/stores/link-open.svelte';
  import { defaultOpenTarget } from '$lib/stores/browser-preferences.svelte';
  import { linkActions, linkText, type MenuLink } from '$lib/utils/link-actions';

  /** An address keeps its start (the host); a path keeps its end (the file's name and line). */
  function shorten(text: string, keepEnd = false): string {
    if (text.length <= 72) return text;
    return keepEnd ? '…' + text.slice(-69) : text.slice(0, 69) + '…';
  }

  function urlItems(url: string, origin: LinkOrigin): ContextMenuItem[] {
    return linkActions({ kind: 'url', url }, { surface: 'desktop', canType: false, hasPanel: true, preferredPage: defaultOpenTarget() })
      .map((a) => ({
        label: a.label,
        testId: `link-menu-${a.id}`,
        action: () => {
          if (a.id === 'copy-link') void navigator.clipboard?.writeText(url).catch(() => {});
          else void openLink(url, origin, a.id === 'open-panel' ? 'panel' : 'system');
        }
      }));
  }

  function pathItems(link: Extract<MenuLink, { kind: 'path' }>, context: PathMenuContext): ContextMenuItem[] {
    return linkActions(link, context.surface).map((a) => ({
      label: a.label,
      testId: `link-menu-${a.id}`,
      action: () => { void context.perform(a.id, link); }
    }));
  }

  function itemsFor(m: LinkMenu): ContextMenuItem[] {
    if (m.kind === 'picker') {
      // Choosing a link opens its own menu at the same place, so what to do with it is still a choice.
      return m.links.map((link) => ({
        label: (link.kind === 'path' ? '📄 ' : '') + shorten(linkText(link), link.kind === 'path'),
        title: linkText(link),
        keepOpen: true,
        testId: 'link-menu-pick',
        action: () => linkMenu.open(link, m.origin, { x: m.x, y: m.y }, m.returnFocus, m.paths)
      }));
    }
    if (m.kind === 'path') return pathItems(m.link, m.context);
    return urlItems(m.url, m.origin);
  }

  function labelOf(m: LinkMenu): string {
    if (m.kind === 'picker') return 'Links on this screen';
    return m.kind === 'path' ? linkText(m.link) : m.url;
  }

  const current = $derived(linkMenu.current);
</script>

{#if current}
  {#key current}
    <ContextMenu
      items={itemsFor(current)}
      x={current.x}
      y={current.y}
      label={labelOf(current)}
      onClose={() => linkMenu.close()}
    />
  {/key}
{/if}
