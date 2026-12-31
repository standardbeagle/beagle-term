<script lang="ts">
  import { describeGrants, type ClaudePermissionRequest } from '$lib/utils/claude-messages';
  import ApprovalCard from './ApprovalCard.svelte';

  interface Props {
    request: ClaudePermissionRequest;
    /** The subagent that asks, when it is not the agent of the chat itself. */
    askedBy?: string;
    onApprove: () => void;
    /** Allow, and the same again for the rest of this session (shown only when the CLI suggests a rule). */
    onAlwaysAllow?: () => void;
    onDeny: () => void;
    /** Why the last answer to it was not sent; then it can also be closed without one ({@link onDismiss}). */
    failure?: string | null;
    onDismiss?: () => void;
  }

  let { request, askedBy, onApprove, onAlwaysAllow, onDeny, failure = null, onDismiss }: Props = $props();
  const grants = $derived(request.sessionGrants ? describeGrants(request.sessionGrants) : '');
</script>

<ApprovalCard {onApprove} always={onAlwaysAllow && grants ? { covers: grants, allow: onAlwaysAllow } : undefined} {onDeny} {failure} {onDismiss}>
  <div class="request">
    {#if askedBy}
      <div class="tool-info" data-testid="permission-asked-by">
        <span class="tool-label">Subagent:</span>
        <span>{askedBy}</span>
      </div>
    {/if}
    <div class="tool-info">
      <span class="tool-label">Tool:</span>
      <span class="tool-name">{request.tool}</span>
    </div>
    {#if request.path}
      <div class="tool-info">
        <span class="tool-label">Path:</span>
        <span class="tool-path">{request.path}</span>
      </div>
    {/if}
    {#if request.description}
      <p class="description">{request.description}</p>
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

  .description {
    margin: 12px 0 0;
    font-size: 0.9em;
    color: var(--text-primary);
    line-height: 1.4;
  }
</style>
