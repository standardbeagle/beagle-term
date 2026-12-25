<script lang="ts">
  /**
   * What the phone shows where agent chats would be while they are off for it. A phone the computer gave "Approve" turns
   * them on right here, with Face ID or a fingerprint that the computer verifies (`Approvals.turnOn`); any other phone is
   * told where to do it on the computer.
   */
  import type { ApprovalState, Approvals } from '../approvals';
  import { CHATS_OFF, CHATS_SCOPE } from '../chats.svelte';

  interface Props {
    /** Absent off the web host: there is nothing to verify with. */
    approvals?: Approvals | null;
    /** What the phone may do, as last read: read again, "Approve" may have been turned on or off at the computer. */
    scopes?: readonly string[];
    /** Called after every try: what this phone may do is read again, also when the answer was lost on the way. */
    onchanged?: () => void;
  }

  let { approvals = null, scopes, onchanged }: Props = $props();

  const WORDS: Record<ApprovalState, string> = {
    unsupported: CHATS_OFF,
    'not-allowed': `${CHATS_OFF} With “Approve” on there too, this phone can turn them on itself.`,
    unregistered: 'Agent chats are off for this phone. You can turn them on here, once Face ID or your fingerprint is set up.',
    ready: 'Agent chats are off for this phone. Once on, it can read every agent chat and take part in it. You turn them off again on your computer.'
  };

  let approval = $state<ApprovalState>('unsupported');
  let busy = $state(false);
  let problem = $state<string | null>(null);

  let reads = 0;
  const load = async (): Promise<void> => {
    const read = ++reads;
    const now = await approvals?.status();
    if (now && read === reads) approval = now.state;
  };
  $effect(() => {
    void scopes;
    void load().catch(() => {});
  });

  // Called straight from the tap: the browser shows the Face ID sheet only then. So setting it up and turning on are two taps.
  async function run(act: (a: Approvals) => Promise<string | null>): Promise<void> {
    if (!approvals || busy) return;
    busy = true;
    problem = null;
    try {
      problem = await act(approvals);
    } catch {
      problem = 'Your computer did not answer. Try again.';
    }
    await load().catch(() => {});
    busy = false;
    onchanged?.();
  }
</script>

<div class="banner" data-testid="mobile-chats-off" data-state={approval}>
  <p>{WORDS[approval]}</p>
  {#if approval === 'unregistered'}
    <button type="button" disabled={busy} onclick={() => void run((a) => a.register())} data-testid="mobile-chats-setup">
      Set up Face ID or fingerprint
    </button>
  {:else if approval === 'ready'}
    <button type="button" disabled={busy} onclick={() => void run((a) => a.turnOn(CHATS_SCOPE))} data-testid="mobile-chats-turn-on">
      {busy ? 'Turning on…' : 'Turn on agent chats'}
    </button>
  {/if}
  {#if problem}<p class="problem" role="alert" data-testid="mobile-chats-problem">{problem}</p>{/if}
</div>

<style>
  .banner {
    display: flex;
    flex-direction: column;
    gap: 10px;
    padding: 12px;
    border-radius: 10px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
    font-size: 15px;
  }

  p {
    margin: 0;
  }

  button {
    min-height: 48px;
    border: none;
    border-radius: 12px;
    background: var(--accent);
    color: var(--text-on-accent);
    font: inherit;
    font-weight: 600;
  }

  button:disabled {
    opacity: 0.6;
  }

  .problem {
    color: var(--intent-error);
    font-size: 14px;
  }
</style>
