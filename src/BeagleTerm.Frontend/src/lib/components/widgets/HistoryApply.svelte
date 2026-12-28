<script lang="ts">
  /** Apply and the way back. The host does it only for exactly the result on screen, and nothing otherwise. */
  import type { GitClient } from '$lib/stores/git';
  import type { HistoryPreview } from './git-history';
  import { appliedText, applyHint, applyLabel, applyRefusalText, leftText, blockedText, extractApplied, stackText, yoursText, type Applied } from './history-apply';

  interface Props {
    preview: HistoryPreview;
    client: GitClient;
    connected: boolean;
    /** How many commits the branch would have. */
    after: number;
    /** The result of the latest change is still being worked out. */
    busy: boolean;
    /** A message is being written, and would be lost. */
    writing: boolean;
    /** The branch may have moved: read it again. */
    onSettled: (applied: boolean) => void;
    /** What the tests of the commits came to. */
    tested?: string | null;
  }

  let { preview, client, connected, after, busy, writing, onSettled, tested = null }: Props = $props();

  let working = $state(false);
  let problem = $state<string | null>(null);
  let gitSaid = $state<string | null>(null);
  let done = $state.raw<{ applied: Applied; wentBack: boolean } | null>(null);

  /** What the user chose for another branch, by its name and commit; without it what the host says. */
  let chosen = $state<Record<string, boolean>>({});
  const stack = $derived((preview.stack ?? []).map((b) => ({ ...b, moves: !b.elsewhere && (chosen[`${b.name} ${b.from}`] ?? b.moves) })));

  const blocked = $derived(blockedText(preview) ?? (writing ? 'Save or cancel the message you are writing first.' : null));
  const canApply = $derived(connected && !busy && !working && blocked === null);
  const shown = $derived(done && done.applied.branch === preview.branch ? done : null);
  /** With newer commits on top, going back would take those away too. */
  const canGoBack = $derived(connected && !busy && !working && shown?.applied.after === preview.head);

  async function send(method: string, params: Record<string, unknown>, wentBack: boolean): Promise<void> {
    working = true;
    problem = gitSaid = null;
    const outcome = await client.call<Record<string, unknown>>(method, params);
    working = false;
    if (outcome.ok) {
      const reply = extractApplied(outcome.value);
      if ('refusal' in reply) {
        problem = [leftText(reply), applyRefusalText(reply.refusal)].filter(Boolean).join(' ');
        gitSaid = reply.message;
        if (reply.refusal === 'stack-changed' && method === 'git:historyGoBack' && done) {
          const moved = (reply.message ?? '').split('\n');
          done = { ...done, applied: { ...done.applied, stack: done.applied.stack.filter((b) => !moved.includes(b.name)) } };
          problem = 'Nothing was changed: these branches have moved since, or are open in a worktree. Press the button again to leave them where they are and move only the rest:';
        }
      }
      else done = { applied: reply, wentBack };
    } else {
      // It can have been done all the same: only the answer is missing.
      problem = `${outcome.error.message} Look below at where your branch is now before you try again.`;
    }
    onSettled(outcome.ok && problem === null);
  }

  function apply(): void {
    if (!canApply) return;
    void send('git:historyApply', {
      head: preview.head, ontoHash: preview.ontoHash, version: preview.draft?.version ?? 0,
      ...(preview.onto === null ? {} : { onto: preview.onto }),
      ...(preview.remembered === null ? {} : { remembered: preview.remembered }),
      ...(preview.uncommitted === null ? {} : { uncommitted: preview.uncommitted }),
      stack: stack.filter((b) => b.moves).map((b) => ({ name: b.name, from: b.from })),
    }, false);
  }

  function goBack(): void {
    if (!shown || !canGoBack) return;
    void send('git:historyGoBack', {
      restorePoint: shown.applied.restorePoint, head: shown.applied.after,
      stack: shown.applied.stack.map((b) => ({ name: b.name, from: b.after })),
    }, !shown.wentBack);
  }
</script>

{#if problem}<div class="problem" role="alert">{problem}{#if gitSaid}<pre>{gitSaid}</pre>{/if}</div>{/if}
{#if shown}
  <div class="done" role="status">
    <span>{appliedText(shown.applied, shown.wentBack)} {yoursText(shown.applied)}</span>
    <button type="button" disabled={!canGoBack} title="Put the branch back on the commits it had before" onclick={goBack}>
      {shown.wentBack ? 'Apply it again' : 'Go back to the earlier commits'}
    </button>
  </div>
{/if}
{#if stack.length}
  <fieldset class="stack">
    <legend>Other branches on these commits</legend>
    {#each stack as b (b.name)}
      <label>
        <input type="checkbox" checked={b.moves} disabled={b.elsewhere || working}
          onchange={(e) => { chosen[`${b.name} ${b.from}`] = e.currentTarget.checked; }} />
        <strong>{b.name}</strong> <span>{stackText(b, b.moves)}</span>
      </label>
    {/each}
  </fieldset>
{/if}
<div class="apply">
  <button type="button" class="primary" disabled={!canApply} onclick={apply}>{working ? 'Working…' : applyLabel(preview, after)}</button>
  {#if tested}<span class="tested">{tested}</span>{/if}
  <span>{blocked ?? applyHint(preview)}</span>
</div>

<style>
  .done, .problem { margin-top: 10px; }
  .apply, .done { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; margin-bottom: 10px; }
  .apply span { color: var(--text-muted); }
  .apply .tested { color: var(--text-primary); }
  .done, .problem { padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .stack { margin: 10px 0 0; padding: 4px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .stack legend, .stack span { color: var(--text-muted); }
  .stack label { display: block; overflow-wrap: anywhere; }
  .stack input { accent-color: var(--focus-ring); }
  pre { margin: 6px 0 0; white-space: pre-wrap; overflow-wrap: anywhere; }
  .problem { margin-bottom: 10px; border-color: var(--intent-warning); }
  button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  .primary { padding: 3px 12px; font-weight: 600; }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>
