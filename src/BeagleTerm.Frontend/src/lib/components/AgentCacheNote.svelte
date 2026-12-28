<script lang="ts">
  /** {@link PromptCacheNote} in the window: what its host says of one agent, with a clock that runs only while there is a line. */
  import { minuteClock } from '$lib/stores/activity-clock.svelte';
  import { promptCache } from '$lib/stores/prompt-cache-window.svelte';
  import PromptCacheNote from './PromptCacheNote.svelte';

  interface Props {
    /** Its process id; an ACP chat's is `acp-<session id>`. */
    agentId: string | null | undefined;
    /** Beside a message field, not an answer: while a turn runs, a message adds nothing the turn does not read anyway. */
    forMessage?: boolean;
    onCompact?: () => void;
    inset?: boolean;
  }
  let { agentId, forMessage = false, onCompact, inset }: Props = $props();

  const record = $derived.by(() => {
    const said = promptCache.of(agentId);
    return forMessage && said?.working ? undefined : said;
  });
  $effect(() => {
    if (record) return minuteClock.acquire();
  });
</script>

<PromptCacheNote {record} now={minuteClock.now} {onCompact} {inset} />
