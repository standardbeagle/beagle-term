import { untrack } from 'svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { send } from '$lib/stores/messages';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import {
  RAIL_DEFAULT_WIDTH as DEFAULT_WIDTH,
  RAIL_MAX_WIDTH as MAX_WIDTH,
  RAIL_MIN_WIDTH as MIN_WIDTH,
  RAIL_PREF_COLLAPSED as PREF_KEY_COLLAPSED,
  RAIL_PREF_WIDTH as PREF_KEY_WIDTH,
  clampStoredRailWidth,
  railCrowdsWork
} from '$lib/utils/rail-width';

/** How wide the rail is, and whether it is collapsed or open over the work: the user's choice, its saving, and the drag. */
export function createRailSize(signal: AbortSignal) {
  let sidebarWidth = $state(DEFAULT_WIDTH);
  let resizing = $state(false);
  let stopDrag: (() => void) | null = null;
  let prefsLoaded = $state(false);
  /** The user's choice, stored (`sidebar.collapsed`). */
  let collapsedPref = $state(false);
  /** Changed here before the stored one arrived: the user's stands, and is saved once it has. */
  let widthTouched = false;
  let collapsedTouched = false;
  /** The window's width, for {@link railCrowdsWork}. */
  let windowWidth = $state(typeof window === 'undefined' ? 0 : window.innerWidth);
  /** Opened over the work while the window is too narrow to give the rail its width. Never stored. */
  let openOver = $state(false);
  const crowded = $derived(railCrowdsWork(windowWidth, sidebarWidth));
  /** What is shown: in a narrow window the rail is collapsed unless opened over the work (rail-width.ts). */
  const collapsed = $derived(crowded ? !openOver : collapsedPref);
  const overlaid = $derived(crowded && openOver);
  function setCollapsed(value: boolean) {
    if (crowded) openOver = !value;
    else {
      collapsedTouched = true;
      collapsedPref = value;
    }
  }
  // A window that stops (or starts) being narrow drops an opening made for the other width.
  $effect(() => {
    void crowded;
    untrack(() => { openOver = false; });
  });
  // Opened over the work, it goes when the user goes back to the work: another desktop chosen, a press outside it.
  // The first desktop to arrive at start is nobody's choice: a rail opened while they loaded stays open.
  let desktopBefore: string | null = null;
  $effect(() => {
    const now = desktopStore.activeDesktopId;
    if (desktopBefore !== null && now !== desktopBefore) untrack(() => { openOver = false; });
    desktopBefore = now;
  });

  function load() {
    // Only flip `prefsLoaded` once ALL keys have answered — otherwise the persist $effect fires
    // after the first reply and poisons the server with defaults for keys whose replies have not
    // arrived. A key that fails or goes silent leaves it false (nothing is persisted this
    // session) rather than overwriting a stored value nobody read; the requests are correlated
    // and bounded, so that is now an outcome instead of a wait that never ends.
    void loadUiPrefs([PREF_KEY_WIDTH, PREF_KEY_COLLAPSED], (key, value) => {
      if (value == null) return;
      if (key === PREF_KEY_WIDTH) {
        // A stored width is the user's choice and is kept, clamped to today's range (§7.7): the
        // 264 default is for a fresh install, not a reason to override a width someone dragged.
        const w = clampStoredRailWidth(value);
        if (w !== null && !widthTouched) sidebarWidth = w;
      } else if (key === PREF_KEY_COLLAPSED) {
        if (!collapsedTouched) collapsedPref = value === 'true';
      }
    }, { signal, label: 'sidebar' }).then((complete) => {
      if (complete) prefsLoaded = true;
    });
  }

  // Persist on change — only after the initial load completes so we don't
  // overwrite the stored value with the default before it arrives.
  $effect(() => {
    if (!prefsLoaded) return;
    send('ui:pref:set', { key: PREF_KEY_COLLAPSED, value: String(collapsedPref) });
  });

  $effect(() => {
    if (!prefsLoaded) return;
    send('ui:pref:set', { key: PREF_KEY_WIDTH, value: String(sidebarWidth) });
  });

  function handleResizeStart(e: MouseEvent) {
    e.preventDefault();
    resizing = true;

    const startX = e.clientX;
    const startWidth = sidebarWidth;

    function onMouseMove(ev: MouseEvent) {
      const rawWidth = startWidth + (ev.clientX - startX);
      if (rawWidth < MIN_WIDTH) {
        setCollapsed(true);
        finish();
        return;
      }
      widthTouched = true;
      sidebarWidth = Math.min(MAX_WIDTH, rawWidth);
    }

    function finish() {
      resizing = false;
      stopDrag = null;
      window.removeEventListener('mousemove', onMouseMove);
      window.removeEventListener('mouseup', finish);
    }

    stopDrag = finish;
    window.addEventListener('mousemove', onMouseMove);
    window.addEventListener('mouseup', finish);
  }

  // A drag still in flight when this unmounts would strand two window listeners.
  $effect(() => () => stopDrag?.());

  function handleResizeDblClick() {
    widthTouched = true;
    sidebarWidth = DEFAULT_WIDTH;
  }

  return {
    get width() { return sidebarWidth; },
    get resizing() { return resizing; },
    get collapsed() { return collapsed; },
    get overlaid() { return overlaid; },
    get windowWidth() { return windowWidth; },
    set windowWidth(value: number) { windowWidth = value; },
    setCollapsed,
    /** The work again: a rail opened over it goes. */
    closeOver() { openOver = false; },
    load, handleResizeStart, handleResizeDblClick
  };
}
