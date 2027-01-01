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
    onSetOption: (optionId: string, value: string) => void;
  }
  let { plan, agentName, options, onTell, onSetOption }: Props = $props();

  const mode = $derived(leavePlanMode(options));

  function approve() {
    // First: the agent reads the message in the mode it is in.
    if (mode) onSetOption(mode.optionId, mode.value);
    onTell(APPROVE_PLAN);
  }
</script>

<ApprovalCard title={`${agentName} has a plan`}
  approvals={[{ label: 'Approve', ...(mode ? { scope: showControls(`takes the agent from its mode “${mode.from}” to “${mode.name}”`) } : {}), act: approve }]}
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
