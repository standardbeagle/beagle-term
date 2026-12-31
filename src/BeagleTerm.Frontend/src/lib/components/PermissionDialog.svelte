<script lang="ts">
  /**
   * What Claude asks leave for, with what is needed to judge it: the lines of a change, the whole command, the whole plan,
   * and what each way to say yes covers.
   */
  import { onMount } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import {
    ACCEPT_EDITS, ACCEPT_EDITS_SCOPE, ASK_EACH_EDIT, EXIT_PLAN_MODE, grantScope, restOfInput,
    type ClaudePermissionAnswer, type ClaudePermissionRequest
  } from '$lib/utils/claude-messages';
  import { showControls } from '$lib/utils/control-marks';
  import type { FileReadReply } from '$lib/utils/editor-file';
  import { changesFile, proposedChange, type ProposedChange as Change } from '$lib/utils/proposed-change';
  import ApprovalCard from './ApprovalCard.svelte';
  import PlanCard from './ai/PlanCard.svelte';
  import ProposedChange from './ai/ProposedChange.svelte';

  interface Props {
    request: ClaudePermissionRequest;
    /** The subagent that asks, when it is not the agent of the chat itself. */
    askedBy?: string;
    /** The session whose host the agent runs on: the file it wants to change is read there. */
    sessionManagerId?: string;
    /** Of a plan: the version the user asked to have changed. */
    planBefore?: string;
    onAnswer: (answer: ClaudePermissionAnswer) => void;
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    /** The reason that answer gave. */
    draft?: string;
    onDismiss?: () => void;
  }

  let { request, askedBy, sessionManagerId, planBefore, onAnswer, failure = null, draft, onDismiss }: Props = $props();

  const isPlan = $derived(request.tool === EXIT_PLAN_MODE);
  const isChange = $derived(changesFile(request));
  const command = $derived(typeof request.input?.command === 'string' ? request.input.command : null);

  const rest = $derived(restOfInput(request, isPlan ? 'plan' : command !== null ? 'command' : isChange ? 'change' : undefined));

  let change = $state.raw<Change | null>(null);
  onMount(() => {
    if (!changesFile(request)) return;
    const reading = new AbortController();
    void proposedChange(request, (path) => tryRequest<FileReadReply>('file:read', { path, sessionId: sessionManagerId }, { signal: reading.signal }))
      .then((read) => { if (!reading.signal.aborted) change = read; });
    return () => reading.abort();
  });

  const allow = (grants?: ClaudePermissionRequest['sessionGrants']) => () => onAnswer({ allow: true, ...(grants ? { grants } : {}) });

  const approvals = $derived(isPlan
    ? [
        { label: 'Approve and accept edits', scope: ACCEPT_EDITS_SCOPE, act: allow(ACCEPT_EDITS) },
        { label: 'Approve and ask for each edit', act: allow(ASK_EACH_EDIT) }
      ]
    : [
        { label: 'Approve', act: allow() },
        ...(request.offersAcceptEdits ? [{ label: 'Accept edits for this session', scope: ACCEPT_EDITS_SCOPE, act: allow(ACCEPT_EDITS) }] : []),
        ...(request.sessionGrants ? [{ label: 'Always allow', scope: showControls(grantScope(request)), act: allow(request.sessionGrants) }] : [])
      ]);
  const changePlan = { open: 'Change the plan…', send: 'Ask for this change', placeholder: 'What should be different in the plan?' };
</script>

<ApprovalCard title={isPlan ? 'Claude has a plan' : undefined} {approvals} denyWithReason={isPlan ? changePlan : undefined}
  onDeny={(reason) => onAnswer({ allow: false, ...(reason ? { reason } : {}) })} {failure} {draft} {onDismiss}>
  <div class="request">
    {#if askedBy}
      <div class="tool-info" data-testid="permission-asked-by">
        <span class="tool-label">Subagent:</span>
        <span>{showControls(askedBy)}</span>
      </div>
    {/if}
    {#if isPlan}
      <PlanCard plan={typeof request.input.plan === 'string' ? request.input.plan : ''} before={planBefore} />
    {:else}
      <div class="tool-info">
        <span class="tool-label">Tool:</span>
        <span class="tool-name">{showControls(request.tool)}</span>
      </div>
      {#if request.path}
        <div class="tool-info">
          <span class="tool-label">Path:</span>
          <span class="tool-path">{showControls(request.path)}</span>
        </div>
      {/if}
      {#if command !== null}
        {#if request.purpose}
          <div class="tool-info" data-testid="permission-purpose">
            <span class="tool-label">Claude says:</span>
            <span>{showControls(request.purpose)}</span>
          </div>
        {/if}
        <pre class="command" data-testid="permission-command">{showControls(command)}</pre>
      {:else if isChange}
        <ProposedChange {change} />
      {:else if request.description && request.description !== request.path}
        <p class="description">{showControls(request.description)}</p>
      {/if}
    {/if}
    {#if rest.length > 0}
      <dl class="rest" data-testid="permission-rest">
        {#each rest as { name, value, risky } (name)}
          <div class:risky><dt>{showControls(name)}:</dt> <dd>{showControls(value)}{risky ? ' (runs without the sandbox)' : ''}</dd></div>
        {/each}
      </dl>
    {/if}
  </div>
</ApprovalCard>

<style>
  .request {
    min-height: 1.5em;
    overflow-y: auto;
    overflow-wrap: anywhere;
  }

  .tool-info {
    display: flex;
    gap: 8px;
    margin-bottom: 8px;
    font-size: 0.9em;
    font-family: var(--font-mono, monospace);
  }

  .tool-label {
    color: var(--text-muted);
    flex-shrink: 0;
  }

  .tool-name {
    color: var(--intent-warning);
    font-weight: 600;
  }

  .tool-path {
    color: var(--text-primary);
    word-break: break-all;
  }

  .command {
    margin: 0;
    padding: 0.4rem 0.6rem;
    border-radius: 3px;
    background: var(--bg-tertiary);
    font-family: var(--font-mono, monospace);
    font-size: 0.9em;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }

  .rest {
    margin: 8px 0 0;
    font-size: 0.85em;
    font-family: var(--font-mono, monospace);
  }

  .rest dt { display: inline; color: var(--text-muted); }
  .rest dd { display: inline; margin: 0; white-space: pre-wrap; }
  .risky, .risky dt { color: var(--intent-warning); }

  .description {
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--text-primary);
    line-height: 1.4;
  }
</style>
