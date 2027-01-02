<script lang="ts">
  /**
   * The window's one Action bar: everything above the desktops that waits on the user's decision about a
   * host or the window itself, in one region, most urgent first.
   *
   * Each row keeps its own store and logic. The bar only decides where they go and how they look together:
   * - This computer's server is held by one the window will not use (`LocalHolderBar`). Nothing local works
   *   until it is answered.
   * - A deploy push is about to close this window (`UpdateWarning`). It has a countdown of a minute.
   * - A host's server is about to stop or be replaced (`ShutdownAlertBar`). It has a countdown.
   * - Hosts on an older server, and replacements in flight (`ReplaceServersBar`).
   * - Restore did not finish (`RestoreStatusPanel`).
   * - Something only the user can do elsewhere, and others wait for it (`ErrandBar`). It stands until it is done.
   *
   * They used to be four separate strips, each with its own border and position, and several at once pushed
   * the desktop down by an unbounded amount. Now they share one landmark, a bounded height that scrolls, and
   * one divider between rows. When nothing is up, the bar takes no room.
   */
  import { untrack } from 'svelte';
  import IsolatedRegion from '$lib/components/IsolatedRegion.svelte';
  import LocalHolderBar from '$lib/components/LocalHolderBar.svelte';
  import LocalServerBar from '$lib/components/LocalServerBar.svelte';
  import UpdateWarning from '$lib/components/UpdateWarning.svelte';
  import ShutdownAlertBar from '$lib/components/ShutdownAlertBar.svelte';
  import ReplaceServersBar from '$lib/components/ReplaceServersBar.svelte';
  import RestoreStatusPanel from '$lib/components/RestoreStatusPanel.svelte';
  import ErrandBar from '$lib/components/posts/ErrandBar.svelte';
  import { posts } from '$lib/stores/posts.svelte';
  import { errandsUp } from '$lib/stores/post-model';
  import { errandsSaid } from '$lib/utils/errand-words';
  import { railClock } from '$lib/stores/rail.svelte';
  import { openPage } from '$lib/stores/browser-open';

  const errands = $derived(errandsUp(posts.all));
  const anyErrand = $derived(errands.length > 0);
  // "since" gains its day once the day is over.
  $effect(() => (anyErrand ? untrack(() => railClock.acquire()) : undefined));
</script>

<!-- Beside the bar: the bar takes no room only while it holds nothing. -->
<span class="visually-hidden" role="status" data-testid="errands-said">{errandsSaid(errands)}</span>
<section class="action-bar" aria-label="Needs your action" data-testid="action-bar">
  <IsolatedRegion name="local holder bar"><LocalHolderBar /></IsolatedRegion>
  <IsolatedRegion name="local server bar"><LocalServerBar /></IsolatedRegion>
  <IsolatedRegion name="update warning"><UpdateWarning /></IsolatedRegion>
  <IsolatedRegion name="shutdown alert bar"><ShutdownAlertBar /></IsolatedRegion>
  <IsolatedRegion name="server replace bar"><ReplaceServersBar /></IsolatedRegion>
  <!-- Above the tabs, so the blank-window case (no layout ever arrived) has something to say and a button. -->
  <IsolatedRegion name="restore status"><RestoreStatusPanel /></IsolatedRegion>
  <IsolatedRegion name="errand bar">
    <ErrandBar {errands} now={railClock.now} open={(p, url) => openPage({ url, sessionManagerId: p.sessionManagerId })}
      done={(p) => posts.errandDone(p)} dismiss={(p) => posts.dismiss([p])} snooze={(p, until) => posts.snooze([p], until)} />
  </IsolatedRegion>
</section>

<style>
  .action-bar {
    display: flex;
    flex-direction: column;
    flex-shrink: 0;
    max-height: 40vh;
    overflow-y: auto;
  }

  /* Nothing up: no room taken (an if-block that renders nothing leaves only comment nodes). */
  .action-bar:not(:has(*)) {
    display: none;
  }

  /* One divider between rows instead of each strip's own (doubled class: outranks a row's own scoped rule). */
  .action-bar.action-bar > :global(*) {
    border-bottom: none;
  }

  .action-bar.action-bar > :global(* + *) {
    border-top: 1px solid var(--border);
  }

  .action-bar:has(> :global(*)) {
    border-bottom: 1px solid var(--border);
  }
</style>
