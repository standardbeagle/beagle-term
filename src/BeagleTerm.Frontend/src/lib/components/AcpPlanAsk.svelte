<script lang="ts">
  /** The plan an `/acp` agent waits for a word on. It asks nothing itself, so each answer goes to it as the user's message. */
  import { APPROVE_PLAN, changePlan, leavePlanMode, REJECT_PLAN, type OpenPlan } from '$lib/stores/acp-plan.svelte';
  import type { AcpConfigOption } from '$lib/stores/acp-chat-state.svelte';
  import { showControls } from '$lib/utils/control-marks';
  import ApprovalCard from './ApprovalCard.svelte';
  import PlanCard from './ai/PlanCard.svelte';

  interface Props {
    plan: OpenPlan;
    agentName: string;
    /** The agent's own settings: one of them may keep it planning. */
    options: AcpConfigOption[];
    onTell: (message: string) => void;
    /** False when the agent refused; the chat says why. */
    onSetOption: (optionId: string, value: string) => Promise<boolean>;
  }
  let { plan, agentName, options, onTell, onSetOption }: Props = $props();

  const mode = $derived(leavePlanMode(options));

  let approving = false;
  async function approve() {
    if (approving) return;
    approving = true;
    // First, and only when it took: an agent that still plans would not carry it out. Otherwise the plan stays open.
    if (!mode || await onSetOption(mode.optionId, mode.value)) onTell(APPROVE_PLAN);
    approving = false;
  }
</script>

<ApprovalCard title={`${agentName} has a plan`}
  approvals={[{ label: 'Approve', ...(mode ? { scope: showControls(`takes the agent from its mode “${mode.from}” to “${mode.name}”`) } : {}), act: () => void approve() }]}
  denyLabel="Reject"
  denyWithReason={{ open: 'Change the plan…', send: 'Ask for this change', placeholder: 'What should be different in the plan?' }}
  onDeny={(what) => onTell(what ? changePlan(what) : REJECT_PLAN)}>
  <div class="plan" data-testid="acp-plan">
    <PlanCard plan={plan.text} before={plan.before} />
    {#if plan.cut}<p>The plan goes on: this is its beginning. Ask the agent for the rest before you approve it.</p>{/if}
  </div>
</ApprovalCard>

<style>
  .plan { min-height: 0; overflow-y: auto; }
  p { margin: 0.5rem 0 0; color: var(--tx-warn); }
</style>
