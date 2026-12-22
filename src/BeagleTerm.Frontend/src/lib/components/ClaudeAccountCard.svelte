<script lang="ts">
  /**
   * "This Claude account is almost used up": which one, what to use next and why, and one button (docs/features/claude-accounts.md).
   * It shows one phase at a time (`phaseOf`). Not a dialog and never focused by itself: it appears while the user works. The ×
   * always closes it, at once. Out of the way while Settings is open, which is where it sends the user for a profile.
   */
  import { claudeAccounts } from '$lib/stores/claude-accounts.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { cardWords, inPlay, nextWords, offerTerms, phaseOf, profileOf, resumeLabel, rowWords } from '$lib/utils/claude-accounts';

  const all = $derived(claudeAccounts.state);
  const card = $derived(settingsDialog.isOpen ? null : claudeAccounts.card);
  const now = $derived(card ? Date.now() : 0);
  const phase = $derived(card ? phaseOf(card) : 'offer');
  const words = $derived(card && all ? cardWords(card, all, now) : null);
  const places = $derived(card ? inPlay(card) : []);
  const offered = $derived(card?.targets.filter((t) => !t.required && t.status === 'offered') ?? []);
  const others = $derived(all?.accounts.filter((a) => a.email !== card?.email && a.email !== card?.next?.email) ?? []);
  const profile = $derived(card?.next && all ? profileOf(all, card.next.email) : null);
  const stopped = $derived(places.filter((t) => t.status === 'verified').reduce((n, t) => n + t.stopped.length, 0));
  const waiting = $derived(places.find((t) => t.status === 'waiting' || t.status === 'ready'));
  const wrong = $derived(places.find((t) => t.status === 'wrong-account'));
  const offering = $derived(phase === 'offer' || phase === 'failed');
  let choosing = $state(false);

  const chooseProfile = () => settingsDialog.open({ category: 'claude' });
  const start = () => void claudeAccounts.switchTo();
</script>

{#if card && words}
  <section class="card" data-phase={phase} class:out={card.level === 'out'} aria-labelledby="claude-card-title" data-testid="claude-account-card">
    <header>
      <h2 id="claude-card-title">{words.title}</h2>
      <button data-panel-close type="button" class="x" aria-label="Close" title="Close. It comes back if the account is used up."
        onclick={() => void claudeAccounts.close()}>&#x2715;</button>
    </header>
    <div aria-live="polite">
      {#each words.lines as line (line)}<p>{line}</p>{/each}
    </div>

    {#if places.length > 1}
      <ul aria-label="Where it is in use">
        {#each places as t (t.hostKey + t.dir)}
          {@const w = rowWords(t, card.next?.email ?? null)}
          <li data-tone={w.tone} data-testid="claude-account-target">
            <span class="dot" aria-hidden="true"></span>
            <div><strong>{hostLabelOf(t.hostKey, t.host)}</strong> <span class="muted">{t.folder}</span><br />{w.text}</div>
          </li>
        {/each}
      </ul>
    {/if}

    {#if offering}
      {#if card.next}
        <div class="next">
          <strong>{card.next.email}</strong>
          <span>{nextWords(card, now).used}</span>
          {#if nextWords(card, now).why}<span class="muted">{nextWords(card, now).why}</span>{/if}
          {#if phase === 'offer' && others.length > 0}
            {#if choosing}
              <div class="choices" role="group" aria-label="Use another account">
                {#each others as o (o.email)}
                  <button type="button" onclick={() => { choosing = false; void claudeAccounts.switchTo({ email: o.email }); }}
                  >{o.email}{o.usedPct !== null ? `, ${Math.floor(o.usedPct)}% used` : ''}</button>
                {/each}
              </div>
            {:else}
              <button type="button" class="link" onclick={() => (choosing = true)}>Use another account</button>
            {/if}
          {/if}
        </div>
        {#if profile}
          {#each offerTerms(card, all!) as line (line)}<p class="terms">{line}</p>{/each}
          <button type="button" class="primary" data-testid="claude-account-main" disabled={claudeAccounts.asking} onclick={start}
          >Open Claude’s sign-in page{phase === 'failed' ? ' again' : ''}</button>
        {:else}
          <p class="terms">First choose the browser profile it is signed in to, once. Claude’s sign-in page opens there, and you press Authorize.</p>
          <button type="button" class="primary" onclick={chooseProfile}>Choose a profile in Settings</button>
        {/if}
      {:else}
        <p><strong>No other account has room.</strong> Agents go on when a limit resets.</p>
      {/if}
    {:else if phase === 'ready'}
      <button type="button" class="primary" data-testid="claude-account-main" onclick={start}>Open it</button>
    {:else if phase === 'waiting' && waiting}
      <div class="actions">
        <button type="button" onclick={() => void claudeAccounts.switchTo({ hostKey: waiting.hostKey, dir: waiting.dir })}>Open the page again</button>
        <button type="button" onclick={() => void claudeAccounts.cancel(waiting.hostKey, waiting.dir)}>{places.length > 1 ? 'Skip this one' : 'Cancel'}</button>
      </div>
    {:else if phase === 'wrong' && wrong}
      <button type="button" class="primary" onclick={chooseProfile}>Choose another profile in Settings</button>
      <div class="actions">
        <button type="button" onclick={start}>Try this profile again</button>
        <button type="button" onclick={() => void claudeAccounts.close()}>Keep this account</button>
      </div>
    {:else if phase === 'done'}
      {#if stopped > 0}
        <button type="button" class="primary" data-testid="claude-account-main" disabled={claudeAccounts.asking} onclick={() => void claudeAccounts.resume()}
        >{resumeLabel(places)}</button>
      {:else}
        <button type="button" class="primary" onclick={() => void claudeAccounts.close()}>Done</button>
      {/if}
    {/if}

    {#if claudeAccounts.error}<p class="error" role="alert">{claudeAccounts.error}</p>{/if}

    {#if offered.length > 0 && profile && (offering || phase === 'done')}
      <details>
        <summary>{offered.length === 1 ? '1 other place is' : `${offered.length} other places are`} on {card.email}, with nothing running</summary>
        <ul>
          {#each offered as t (t.hostKey + t.dir)}
            <li data-tone="idle">
              <span class="dot" aria-hidden="true"></span>
              <div><strong>{hostLabelOf(t.hostKey, t.host)}</strong> <span class="muted">{t.folder}</span><br />{rowWords(t, card.next?.email ?? null).text}</div>
              <button type="button" class="link" onclick={() => void claudeAccounts.switchTo({ hostKey: t.hostKey, dir: t.dir })}>Switch it too</button>
            </li>
          {/each}
        </ul>
      </details>
    {/if}
  </section>
{/if}

<style>
  .card {
    --edge: var(--intent-warning);
    position: fixed;
    top: 64px;
    right: 16px;
    z-index: 900;
    width: min(392px, calc(100vw - 32px));
    max-height: calc(100vh - 116px);
    overflow-y: auto;
    box-sizing: border-box;
    padding: 16px;
    border: 1px solid var(--border-strong, var(--border));
    border-top: 3px solid var(--edge);
    border-radius: 8px;
    background: var(--surface-raised);
    color: var(--text-primary);
    box-shadow: 0 8px 28px rgb(0 0 0 / 30%);
    font-size: 0.92em;
    line-height: 1.45;
    overflow-wrap: anywhere;
  }
  .card.out, .card[data-phase='wrong'] { --edge: var(--intent-error); }
  .card[data-phase='waiting'], .card[data-phase='ready'], .card[data-phase='starting'] { --edge: var(--intent-info); }
  .card[data-phase='done'] { --edge: var(--intent-success); }
  header { display: flex; align-items: flex-start; gap: 8px; }
  h2 { flex: 1; margin: 0; font-size: 1.14em; font-weight: 600; line-height: 1.35; }
  p { margin: 4px 0 0; }
  .muted { color: var(--text-muted); }
  .terms { margin-top: 10px; }
  .terms + .terms { margin-top: 4px; }
  .error { margin-top: 8px; color: var(--intent-error); }
  .next { display: flex; flex-direction: column; align-items: flex-start; margin-top: 12px; padding: 10px 12px; border-radius: 6px; background: var(--surface-base); }
  .choices, .actions { display: flex; flex-wrap: wrap; gap: 8px; }
  .choices { margin-top: 6px; }
  .actions { margin-top: 12px; }
  .actions button { flex: 1 1 0; white-space: nowrap; }
  ul { list-style: none; margin: 10px 0 0; padding: 0; }
  li { display: flex; align-items: flex-start; gap: 10px; padding: 6px 0; }
  li > div { flex: 1; min-width: 0; }
  .dot { flex: none; width: 8px; height: 8px; margin-top: 0.45em; border-radius: 50%; background: var(--text-muted); }
  li[data-tone='you'] .dot { background: var(--intent-warning); }
  li[data-tone='busy'] .dot { background: var(--intent-info); }
  li[data-tone='good'] .dot { background: var(--intent-success); }
  li[data-tone='bad'] .dot { background: var(--intent-error); }
  button { font: inherit; cursor: pointer; }
  button:focus-visible, summary:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .choices button, .actions button { padding: 5px 12px; border: 1px solid var(--border); border-radius: 6px; background: transparent; color: var(--text-primary); }
  .choices button:hover, .actions button:hover { background: var(--bg-hover); }
  .card .primary { width: 100%; margin-top: 12px; padding: 8px 12px; border: 1px solid transparent; border-radius: 6px; background: var(--accent); color: var(--on-accent); font-weight: 600; }
  .card .primary:disabled { opacity: 0.6; cursor: progress; }
  .link { flex: none; margin-top: 4px; padding: 0; border: none; background: none; color: var(--accent); text-decoration: underline; text-underline-offset: 2px; }
  li .link { margin-top: 0; }
  .x { flex: none; padding: 0 4px; border: none; background: none; color: var(--text-muted); }
  .x:hover { color: var(--text-primary); }
  details { margin-top: 12px; }
  summary { cursor: pointer; color: var(--text-muted); }
</style>
