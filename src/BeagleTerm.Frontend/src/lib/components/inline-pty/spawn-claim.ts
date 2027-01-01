/** The keyboard for a terminal the user just started: asked of the focus owner, and handed on when the block is replaced before it settled. */
import { centerFocus, SPAWN_SETTLE_MS, type SpawnClaim } from '$lib/stores/center-focus.svelte';
import { desktopOf, focusIsLost } from '$lib/utils/center-focus';
import type { PtyInstance } from '$lib/utils/pty-setup';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { Typing } from './typing.svelte';

export function createSpawnClaim(block: PtyBlock, props: BlockProps, typing: Typing) {
  /** Keys the focus owner held while this terminal was on its way (center-focus typeahead). */
  let unregisterTypeSink: (() => void) | null = null;
  /** Waiting for the terminal's first focus to move the input's typed-ahead text into it. */
  let stopTypeaheadWatch: (() => void) | null = null;
  /** This block's granted spawn claim, handed on if the block unmounts before it settled. */
  let ownClaim: SpawnClaim | null = null;
  let ownClaimAt = 0;
  /**
   * Where the claim was granted: the element and its desktop, both taken then. Teardown cannot
   * work them out — by the time it runs the block is out of the document (no desktop above it)
   * and `bind:this` may be null — so a hand-over computed there never happened and the keys this
   * block held died with it.
   */
  let ownClaimHost: HTMLElement | null = null;
  let ownClaimDesktop: string | null = null;

  /** Unmounted mid-start: to the block that replaces this one. */
  function handOver() {
    // Unmounting mid-start (the execution re-keyed, the output regrouped): the block that
    // replaces this one for the same process carries on with the claim and the held keys.
    const host = ownClaimHost;
    if (ownClaim && !block.exited && host && Date.now() - ownClaimAt < SPAWN_SETTLE_MS) {
      const active = document.activeElement;
      centerFocus.handOverSpawn(ownClaimDesktop, block.processId ?? props.attachSessionId ?? null, {
        claim: ownClaim,
        pending: block.processId ? '' : typing.pendingInput,
        hadFocus: !!active && host.contains(active)
      });
    }
    ownClaim = null;
    ownClaimHost = null;
    ownClaimDesktop = null;
  }

  /** `record`: its program had ended when the block was mounted, so it takes no keyboard. */
  function take(pty: PtyInstance, record: boolean) {
    // Typed-ahead keys the focus owner held for this terminal go to its program.
    if (block.containerRef) {
      unregisterTypeSink = centerFocus.registerTypeSink(block.containerRef, (data, paste) => {
        if (block.exited) return;
        if (paste) block.pty?.terminal.paste(data);
        else block.pty?.terminal.input(data, true);
      });
    }

    // A terminal the user just started takes the keyboard — through the focus owner, which
    // refuses when the user has moved on since submitting, the desktop is not on screen, or the
    // block is only re-attaching (a restore, a tmux pane, a reconnect). It used to focus itself
    // unconditionally on every fresh spawn, up to 30s after the submit if the route waited.
    // A block for this same process that unmounted while starting (re-keyed, regrouped) hands
    // its claim and held keys to this one.
    const adopted = block.containerRef && !record ? centerFocus.adoptSpawn(desktopOf(block.containerRef), props.attachSessionId ?? null, block.containerRef) : null;
    if (adopted && block.containerRef) {
      // Typed in the block before this one, so before anything typed here.
      if (adopted.pending) typing.pendingInput = adopted.pending + typing.pendingInput;
      ownClaim = adopted.claim;
      ownClaimAt = Date.now();
      ownClaimHost = block.containerRef;
      ownClaimDesktop = desktopOf(block.containerRef);
      if (adopted.hadFocus || focusIsLost(document.activeElement)) {
        block.focused = true;
        pty.terminal.focus();
        props.onFocus?.();
      }
      watchFirstFocus(adopted.claim);
    } else if ((!props.attachSessionId || props.fromCommand) && block.containerRef && !record) {
      // A terminal the user just started takes the keyboard — through the focus owner, which
      // refuses when the user has moved on since submitting, the desktop is not on screen, or the
      // block is only re-attaching (a restore, a tmux pane, a reconnect). It used to focus itself
      // unconditionally on every fresh spawn, up to 30s after the submit if the route waited.
      const claim = centerFocus.claimSpawn(block.containerRef, { spawned: !props.attachSessionId, key: props.attachSessionId, submittedAt: props.submittedAt, untyped: props.untyped });
      if (claim.granted) {
        ownClaim = claim;
        ownClaimAt = Date.now();
        ownClaimHost = block.containerRef;
        ownClaimDesktop = desktopOf(block.containerRef);
        block.focused = true;
        // What the user typed into the command input after submitting was meant for this program.
        // Before the focus: that puts in what was held after it (center-focus landHeld).
        if (claim.typeahead) pty.terminal.input(claim.typeahead, true);
        pty.terminal.focus();
        props.onFocus?.();
        watchFirstFocus(claim);
      }
    } else if (block.containerRef && !record) {
      centerFocus.noteAttached(block.containerRef);
    }
  }

  /**
   * The xterm may not take focus yet (the block mounts before it is laid out); keys typed until
   * it does still land in the input. Move them when the terminal gets the keyboard.
   */
  function watchFirstFocus(claim: SpawnClaim) {
    const host = block.containerRef;
    if (!host) return;
    const take = () => {
      const more = claim.takeTypeahead();
      if (more && !block.exited) block.pty?.terminal.input(more, true);
    };
    if (host.contains(document.activeElement)) {
      take();
      return;
    }
    const onFirstFocus = () => {
      host.removeEventListener('focusin', onFirstFocus);
      stopTypeaheadWatch = null;
      take();
    };
    host.addEventListener('focusin', onFirstFocus);
    stopTypeaheadWatch = () => host.removeEventListener('focusin', onFirstFocus);
  }

  function dispose() {
    unregisterTypeSink?.();
    unregisterTypeSink = null;
    stopTypeaheadWatch?.();
    stopTypeaheadWatch = null;
  }

  return {
    handOver, take, dispose
  };
}
