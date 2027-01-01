<script lang="ts">
  /**
   * "Use OPENAI_API_KEY on beagle@buildhost3?" (docs/design/secrets/SPEC.md §6.2) — asked by the GUI
   * backend before a secret that reaches a host only through `hosts:*` is lent there. Self-mounting:
   * it subscribes its own store and asks for questions raised before the page loaded, so App only
   * places it.
   *
   * Escape and "Not now" answer `not-now` — lend nothing, ask on the next connect. Deny is only ever
   * the Deny button: a dismissal must not be remembered as a refusal.
   */
  import { hostLabelOf } from '$lib/utils/host-name';
  import { showControls, showPath } from '$lib/utils/control-marks';
  import { secretConsentStore, type SecretConsentAnswer, type SecretConsentQuestion } from '$lib/stores/secret-consent.svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { untrack } from 'svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processConnectionKey } from '$lib/stores/connection.svelte';
  import { describeScope } from '$lib/stores/secrets.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { consentHolds, syncConsentHolds } from '$lib/stores/secret-consent-activity';

  let refuseRef: HTMLButtonElement | undefined = $state();
  let now = $state(Date.now());

  $effect(() => secretConsentStore.subscribe());

  const current = $derived(secretConsentStore.current);

  // The terminals on an asked host wait on the user until the question ends (SPEC §6.2).
  const owned = new Set<string>();
  $effect(() => {
    const processes = desktopStore.desktops.flatMap((d) => d.processes);
    syncConsentHolds(processActivity, consentHolds(secretConsentStore.pending, processes, processConnectionKey, processActivity.holdCleared), owned);
  });
  $effect(() => () => syncConsentHolds(processActivity, new Map(), owned));
  const more = $derived(Math.max(0, secretConsentStore.pending.length - 1));

  $effect(() => {
    if (!current) return;
    const tick = setInterval(() => {
      now = Date.now();
      for (const q of secretConsentStore.pending) if (q.deadline <= now) secretConsentStore.expire(q.correlationId);
    }, 1000);
    return () => clearInterval(tick);
  });

  // Focus the button that allows nothing, once per question ("Not now" for a lend, which is no refusal either): Enter on a
  // question that appeared mid-typing, or a held Enter on the "Answer now" that brought it, must not give a key away.
  // And only when the user is not typing: an agent asks for a secret on its own schedule, and the
  // next keystroke meant for a terminal would answer it (center-focus claimDialog).
  $effect(() => {
    const asked = current ? refuseRef : undefined;
    if (!asked) return;
    // The clock ticks once a second: a question counts down from its own start, not from the last tick.
    now = Date.now();
    untrack(() => centerFocus.claimDialog(asked));
    return () => centerFocus.releaseDialog(asked);
  });

  function answer(q: SecretConsentQuestion, a: SecretConsentAnswer) {
    secretConsentStore.answer(q.correlationId, a);
  }

  function secondsLeft(q: SecretConsentQuestion): number {
    return Math.max(0, Math.ceil((q.deadline - now) / 1000));
  }

  /**
   * `beagle@buildhost3:22` reads as `beagle@buildhost3`: the host by its one name (a rename included),
   * with the user part kept — that is who can read the secret there.
   */
  function hostOf(key: string): string {
    const user = userOf(key);
    const host = hostLabelOf(key);
    return user ? `${user}@${host}` : host;
  }
  function userOf(key: string): string | null {
    const at = key.indexOf('@');
    return at > 0 ? key.slice(0, at) : null;
  }
  function namesOf(q: SecretConsentQuestion): string {
    return q.names.length <= 3 ? q.names.join(', ') : `${q.names.slice(0, 3).join(', ')} and ${q.names.length - 3} more`;
  }

  /** The terminal that asks, by the name its tile has. */
  function askerOf(q: SecretConsentQuestion): string {
    const id = q.terminal?.processId;
    const label = id ? desktopStore.locateDaemonProcess(id)?.label : null;
    return label ? `The terminal “${showControls(label)}”` : 'A terminal';
  }

  /** Where a secret may go, by the names Settings uses for it. */
  function placesOf(scopes: string[]): string {
    return scopes.length === 0 ? 'nowhere yet' : showControls(scopes.map(describeScope).join(', '));
  }

  /** The whole command: what is hidden gets a mark, and empty lines, which could push the rest out of sight, are counted. */
  function commandOf(command: string): string {
    return showControls(command).replace(/\n(?:[ \t]*\n){3,}/g, (gap) => `\n⟨${gap.split('\n').length - 2} empty lines⟩\n`);
  }

  const HANDED_OUT = {
    auto: 'put into every new terminal',
    'auto-agents': 'put into every new terminal, agents too',
    'on-request': 'handed out only when asked for'
  } as const;

  type TerminalAsk = NonNullable<SecretConsentQuestion['terminal']>;

  function countOf(q: SecretConsentQuestion): string {
    return q.names.length === 1 ? q.names[0] : `${q.names.length} secrets`;
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key === 'Escape' && current) {
      event.preventDefault();
      answer(current, 'not-now');
    }
  }
</script>

<!-- Each secret as it would be in the vault. -->
{#snippet places(stores: TerminalAsk['stores'], testId: string)}
  <ul class="names" data-testid={testId}>
    {#each stores as s (s.name)}
      <li>
        <code>{s.name}</code>{#if s.aliases.length > 0}, also set as <code>{s.aliases.join(', ')}</code>{/if}:
        {placesOf(s.scopes)}; {HANDED_OUT[s.delivery]}{#if s.description}; described as “{showControls(s.description)}”{/if}
      </li>
    {/each}
  </ul>
{/snippet}

{#if current}
  {@const q = current}
  {@const user = userOf(q.connectionKey)}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div class="overlay" onkeydown={handleKeyDown} data-testid="secret-consent-dialog">
    {#if q.kind === 'store'}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap data-kind="store">
      <h2 id="secret-consent-title">
        {#if q.terminal}
          Store {namesOf(q)} in your vault?
        {:else}
          Store {namesOf(q)} from <span class="host">{hostOf(q.connectionKey)}</span>?
        {/if}
      </h2>
      {#if q.terminal}
      <p id="secret-consent-body" class="body">
        {askerOf(q)} on this computer asked for this. Only store {q.names.length === 1 ? 'it' : 'them'} if you know about this request.
      </p>
      {@render places(q.terminal.stores, 'secret-store-places')}
      {:else}
      <p id="secret-consent-body" class="body">
        A program on that host asked to add {q.names.length === 1 ? 'this secret' : 'these secrets'} to your vault on this
        computer. Only store {q.names.length === 1 ? 'it' : 'them'} if you just ran <code>bctl secret</code> there yourself.
        {q.names.length === 1 ? 'It' : 'They'} will be usable on this computer and on that host.
      </p>
      {/if}
      {#if q.replacing.length > 0}
        <p class="body" data-testid="secret-store-replacing">
          Replaces what the vault holds for {q.replacing.join(', ')}.
        </p>
      {/if}
      {#if !q.terminal && q.names.length > 3}
        <ul class="names">
          {#each q.names as name (name)}<li><code>{name}</code></li>{/each}
        </ul>
      {/if}
      <p class="note">
        Not answering stores nothing ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions">
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={refuseRef} onclick={() => answer(q, 'deny')}
          data-testid="secret-store-deny">Don't store</button>
        <button type="button" class="primary" onclick={() => answer(q, 'store')} data-testid="secret-store-accept">Store</button>
      </div>
    </div>
    {:else if q.kind === 'delivery'}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap data-kind="delivery">
      <h2 id="secret-consent-title">
        {#if q.delivery === 'on-request'}
          Hand out {countOf(q)} only when asked for?
        {:else}
          Put {countOf(q)} into every new terminal{q.delivery === 'auto-agents' ? ', agents too' : ''}?
        {/if}
      </h2>
      <p id="secret-consent-body" class="body">
        {#if q.terminal}{askerOf(q)} on this computer{:else}A program on <span class="host">{hostOf(q.connectionKey)}</span>{/if} asked for this change. The
        {q.names.length === 1 ? 'key itself stays as it is' : 'keys themselves stay as they are'}.
        {#if q.delivery === 'on-request'}
          New terminals no longer get {q.names.length === 1 ? 'it' : 'them'} by themselves, on any host; a command gets
          {q.names.length === 1 ? 'it' : 'one'} with <code>bctl secret run</code>. A host that isn't connected now follows
          when it next connects, or within 12 hours.
        {:else}
          Every program in a new terminal can read {q.names.length === 1 ? 'it' : 'them'}, on each host
          {q.names.length === 1 ? 'it is' : 'they are'} allowed on. {q.delivery === 'auto-agents'
            ? 'So can an agent, which can print a key or send it on.'
            : 'A terminal started as an agent does not get ' + (q.names.length === 1 ? 'it' : 'them') + ', unless its host still runs an older session server.'}
        {/if}
        Only change {q.names.length === 1 ? 'it' : 'them'} if you know about this request.
      </p>
      <ul class="names" data-testid="secret-delivery-names">
        {#each q.names as name (name)}<li><code>{name}</code></li>{/each}
      </ul>
      <p class="note">
        Not answering changes nothing ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions">
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={refuseRef} onclick={() => answer(q, 'deny')}
          data-testid="secret-delivery-deny">Don't change</button>
        <button type="button" class="primary" onclick={() => answer(q, 'change')} data-testid="secret-delivery-accept">Change</button>
      </div>
    </div>
    {:else if q.kind === 'hook' && q.terminal}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap data-kind="hook">
      <h2 id="secret-consent-title">Run this command after every backup?</h2>
      <pre class="command" data-testid="secret-hook-command">{commandOf(q.terminal.command)}</pre>
      <p id="secret-consent-body" class="body">
        {askerOf(q)} on this computer asked for this. The command runs as you, after each backup of your secrets{#if q.terminal.timeoutSeconds},
        for {q.terminal.timeoutSeconds} seconds at most{/if}, and takes the place of the one that is set now.
        {#if q.terminal.command.includes('\n')}It has {q.terminal.command.split('\n').length} lines.{/if}
        {#if q.names.length > 0}
          It can read <code data-testid="secret-hook-secrets">{q.names.join(', ')}</code>.
        {:else}
          It gets none of your secrets.
        {/if}
        Only set it if you know about this request.
      </p>
      <p class="note">
        Not answering changes nothing ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions">
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={refuseRef} onclick={() => answer(q, 'deny')}
          data-testid="secret-hook-deny">Don't set it</button>
        <button type="button" class="primary" onclick={() => answer(q, 'change')} data-testid="secret-hook-accept">Set the command</button>
      </div>
    </div>
    {:else if q.kind === 'folder' && q.terminal}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap data-kind="folder">
      <h2 id="secret-consent-title">{q.terminal.folder ? 'Keep the backups of your secrets in this folder?' : 'Stop backing up your secrets?'}</h2>
      {#if q.terminal.folder}<pre class="command path" data-testid="secret-folder-path">{showPath(q.terminal.folder)}</pre>{/if}
      <p id="secret-consent-body" class="body">
        {askerOf(q)} on this computer asked for this.
        {#if q.terminal.currentFolder}Backups go to <code data-testid="secret-folder-current">{showPath(q.terminal.currentFolder)}</code> now.{:else}No folder is set now.{/if}
        Only change it if you know about this request.
      </p>
      <p class="note">
        Not answering changes nothing ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions">
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={refuseRef} onclick={() => answer(q, 'deny')}
          data-testid="secret-folder-deny">Don't change</button>
        <button type="button" class="primary" onclick={() => answer(q, 'change')}
          data-testid="secret-folder-accept">{q.terminal.folder ? 'Use this folder' : 'Stop backups'}</button>
      </div>
    </div>
    {:else if q.kind === 'restore' && q.terminal}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap data-kind="restore">
      <h2 id="secret-consent-title">
        {q.names.length === 0 ? "Use this backup's recovery key?" : `Restore ${countOf(q)} from a backup?`}
      </h2>
      <p id="secret-consent-body" class="body">
        {askerOf(q)} on this computer asked for this. Only restore it if you know about this request.
      </p>
      {#if q.terminal.stores.length > 0}{@render places(q.terminal.stores, 'secret-restore-places')}{/if}
      {#if q.replacing.length > 0}
        <p class="body" data-testid="secret-restore-replacing">
          Replaces what the vault holds for {q.replacing.join(', ')}.
        </p>
      {/if}
      {#if q.terminal.adoptsRecoveryKey}
        <p class="body" data-testid="secret-restore-recovery">
          This computer has no recovery key. The backup's becomes its key: whoever has that key can open the backups made here.
        </p>
      {/if}
      <p class="note">
        Not answering restores nothing ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions">
        <span class="spacer"></span>
        <button type="button" class="plain" bind:this={refuseRef} onclick={() => answer(q, 'deny')}
          data-testid="secret-restore-deny">Don't restore</button>
        <button type="button" class="primary" onclick={() => answer(q, 'change')} data-testid="secret-restore-accept">Restore</button>
      </div>
    </div>
    {:else}
    <div class="card" role="alertdialog" aria-modal="true" aria-labelledby="secret-consent-title"
      aria-describedby="secret-consent-body" use:focusTrap>
      <h2 id="secret-consent-title">
        Use {namesOf(q)} on <span class="host">{hostOf(q.connectionKey)}</span>?
      </h2>
      <p id="secret-consent-body" class="body">
        Anything running as {#if user}<code>{user}</code>{:else}your user{/if} on that host, including agents,
        will be able to read {q.names.length === 1 ? 'it' : 'them'} while {q.names.length === 1 ? 'it is' : 'they are'} there.
        {q.names.length === 1 ? 'It is' : 'They are'} held in memory only and forgotten after 12 hours without this app.
      </p>
      {#if q.names.length > 3}
        <ul class="names">
          {#each q.names as name (name)}<li><code>{name}</code></li>{/each}
        </ul>
      {/if}
      <p class="note">
        Not answering lends nothing; the question stays in the Inbox ({secondsLeft(q)}s).
        {#if more > 0}{more} more {more === 1 ? 'question' : 'questions'} waiting.{/if}
      </p>
      <div class="actions four">
        <button type="button" class="quiet" bind:this={refuseRef} onclick={() => answer(q, 'not-now')} data-testid="secret-consent-not-now">Not now</button>
        <span class="spacer"></span>
        <button type="button" class="plain" onclick={() => answer(q, 'deny')} data-testid="secret-consent-deny">Deny</button>
        <button type="button" class="plain" onclick={() => answer(q, 'allow-once')}
          data-testid="secret-consent-allow-once">Allow once</button>
        <button type="button" class="primary" onclick={() => answer(q, 'allow-host')}
          data-testid="secret-consent-allow-host">Allow on this host</button>
      </div>
    </div>
    {/if}
  </div>
{/if}

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 520px;
    width: 90%;
    max-height: 85vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  .host, code {
    font-family: var(--font-mono, monospace);
  }

  .body {
    margin: 0 0 12px;
    font-size: 0.85em;
    color: var(--text-primary);
    border-left: 3px solid var(--intent-warning);
    padding-left: 10px;
  }

  .names {
    margin: 0 0 12px;
    padding-left: 18px;
    font-size: 0.8em;
    color: var(--text-primary);
  }

  .command {
    margin: 0 0 12px;
    padding: 8px 10px;
    max-height: 30vh;
    overflow-y: auto;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
  }

  /* All of it, whatever its length: its last name says which folder it is. */
  .path {
    max-height: none;
  }

  .note {
    margin: 0 0 12px;
    font-size: 0.75em;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .spacer {
    flex: 1;
  }

  /* Too narrow for four in a row: one under the other, in the same order, so the main one is last and none is left on
     a line of its own. */
  @media (max-width: 600px) {
    .four { flex-direction: column; }
    .four .spacer { display: none; }
  }

  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background: transparent;
    color: var(--text-primary);
  }

  button:hover {
    background-color: var(--surface-hover);
  }

  .quiet {
    border-color: transparent;
  }

  .primary {
    background-color: var(--accent);
    border-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 500;
  }

  .primary:hover {
    background-color: color-mix(in srgb, var(--accent) 85%, white);
  }
</style>
