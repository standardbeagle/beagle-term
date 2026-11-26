<script lang="ts">
  /** Gives the chat it wraps its pane controls (chat-pane-context.ts). Renders nothing itself. */
  import type { Snippet } from 'svelte';
  import { setChatPaneControls, type ChatPaneControls } from './chat-pane-context';

  interface Props {
    controls: ChatPaneControls;
    children: Snippet;
  }

  let { controls, children }: Props = $props();

  // The object is read through its getters at use, so a changing mode reaches the chat; the
  // wrapper is keyed by slot, so `controls` itself never changes under it.
  // svelte-ignore state_referenced_locally
  setChatPaneControls(controls);
</script>

{@render children()}
