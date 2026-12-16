<script lang="ts">
  /**
   * The messages a terminal's agent has not read, on a phone: the window's list (`MessageList`) in a bottom sheet. Asked
   * of the terminal's host when opened and again when the count moves; looking takes nothing from the agent.
   */
  import { untrack } from 'svelte';
  import MessageList from '$lib/components/marks/MessageList.svelte';
  import { mergeShown, type ShownMessage } from '$lib/utils/unread-messages';
  import { terminalName, type TerminalActivity } from '../inbox-model';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import BottomSheet from './BottomSheet.svelte';

  interface Props {
    store: MobileInboxStore;
    activity: TerminalActivity;
    onclose: () => void;
  }
  let { store, activity, onclose }: Props = $props();

  let shown = $state.raw<ShownMessage[]>([]);
  let loading = $state(true);
  let error = $state<string | null>(null);
  const unread = $derived(activity.unread ?? 0);

  $effect(() => {
    void unread;
    untrack(() => {
      void store.loadMessages(activity).then((r) => {
        loading = false;
        error = r.ok ? null : r.error;
        if (r.ok) shown = mergeShown(shown, r.messages);
      });
    });
  });
</script>

<BottomSheet title={`Messages for ${terminalName(activity)}`} {onclose} testid="mobile-messages">
  <MessageList messages={shown} now={store.now} {loading} {error} />
  <p class="note">Reading them here does not mark them read: the agent still gets them.</p>
</BottomSheet>

<style>
  .note { margin: 12px 0 0; font-size: 14px; color: var(--text-muted); }
</style>
