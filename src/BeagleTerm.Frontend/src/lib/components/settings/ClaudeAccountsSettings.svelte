<!--
  Settings → Claude accounts (docs/features/claude-accounts.md): which browser profile each account is signed in to, and when
  BeagleTerm offers to switch. The backend keeps it; every change applies at once.
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { claudeAccounts } from '$lib/stores/claude-accounts.svelte';
  import { DEFAULT_THRESHOLD, limitName, settingOf, when, withSetting, type ClaudeAccountRow, type ClaudeAccountSetting } from '$lib/utils/claude-accounts';
  import { hostLabelOf } from '$lib/utils/host-name';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Switch from './kit/Switch.svelte';

  const s = $derived(claudeAccounts.state);
  let loading = $state(false);
  let adding = $state('');

  onMount(() => { void refresh(); });
  async function refresh() {
    loading = true;
    await claudeAccounts.refresh();
    loading = false;
  }

  function change(row: ClaudeAccountSetting, patch: Partial<ClaudeAccountSetting>) {
    if (s) void claudeAccounts.save(withSetting(s.settings, { ...row, ...patch }));
  }

  /** The picker's values: "browser|profile folder", "" for none, "new|browser" to make one. */
  function pick(row: ClaudeAccountSetting, value: string) {
    const [a, b] = value.split('|');
    if (a === 'new') void claudeAccounts.createProfile(row.email, b);
    else change(row, value ? { browser: a, profile: b } : { browser: null, profile: null });
  }

  function percent(event: Event, row: ClaudeAccountSetting, key: 'threshold' | 'early') {
    const input = event.currentTarget as HTMLInputElement;
    const n = input.value.trim() === '' ? null : Math.round(Number(input.value));
    if (n !== null && !Number.isFinite(n)) return;
    change(row, key === 'threshold' ? { threshold: n ?? DEFAULT_THRESHOLD } : { early: n });
  }

  function used(a: ClaudeAccountRow): string {
    if (a.usedPct === null) return 'No reading of its use';
    return `${Math.floor(a.usedPct)}% of its ${limitName(a.window)} used${a.resetsAt ? `, resets ${when(a.resetsAt, Date.now())}` : ''}`;
  }

  function add() {
    const email = adding.trim();
    if (!s || !/^\S+@\S+$/.test(email) || s.accounts.some((a) => a.email.toLowerCase() === email.toLowerCase())) return;
    // Kept only once it has a profile or a percent of its own: the list shows it until then because it is being set up.
    extra = [...extra, { email, usedPct: null, window: null, resetsAt: null, places: [] }];
    adding = '';
  }
  let extra = $state<ClaudeAccountRow[]>([]);
  const rows = $derived([...(s?.accounts ?? []), ...extra.filter((e) => !s?.accounts.some((a) => a.email.toLowerCase() === e.email.toLowerCase()))]);
</script>

<SettingGroup title="Accounts"
  description="Choose the browser profile each account is signed in to claude.ai in. When an account is almost used up, BeagleTerm offers to open Claude's sign-in page in the next one's profile. You press Authorize there, and your agents carry on with that account.">
  {#if !s}
    <p class="sk-muted">Reading your hosts…</p>
  {:else}
    {#if s.browsers.length === 0}
      <p class="sk-warn" role="status">No Chrome, Edge or Brave was found on this computer. Install one, then come back.</p>
    {/if}
    <ul class="accounts">
      {#each rows as a (a.email)}
        {@const set = settingOf(s.settings, a.email)}
        {@const browser = s.browsers.find((b) => b.id === set.browser)}
        {@const id = a.email.replace(/\W/g, '-')}
        <li data-testid="claude-account-row">
          <div class="who">
            <strong>{a.email}</strong>
            <span class="sk-muted">{used(a)}</span>
            {#if a.places.length > 0}
              <span class="sk-muted">Claude Code uses it on {a.places.map((p) => `${hostLabelOf(p.hostKey, p.host)}${p.folder === '~/.claude' ? '' : ` (${p.folder})`}${p.sessions ? `, ${p.sessions} ${p.sessions === 1 ? 'agent' : 'agents'} running` : ''}`).join('; ')}</span>
            {/if}
          </div>
          <div class="fields">
            <label for="{id}-profile">Browser profile</label>
            <div>
              <div class="line">
                <select id="{id}-profile" class="sk-select" value={browser ? `${set.browser}|${set.profile}` : ''} aria-describedby="{id}-profile-hint"
                  onchange={(e) => pick(set, e.currentTarget.value)}>
                  <option value="">Not chosen</option>
                  {#each s.browsers as b (b.id)}
                    <optgroup label={b.label}>
                      {#each b.profiles as p (p.dir)}<option value="{b.id}|{p.dir}">{b.label}: {p.name}</option>{/each}
                      {#if set.browser === b.id && set.profile && !b.profiles.some((p) => p.dir === set.profile)}
                        <option value="{b.id}|{set.profile}">{b.label}: {set.profile} (new)</option>
                      {/if}
                      <option value="new|{b.id}">Make a new {b.label} profile</option>
                    </optgroup>
                  {/each}
                </select>
                {#if set.browser && set.profile}
                  <button type="button" class="sk-btn" onclick={() => void claudeAccounts.openProfile(set.browser!, set.profile!)}>Open claude.ai there</button>
                {/if}
              </div>
              <div id="{id}-profile-hint" class="sk-hint">
                {set.profile ? `Open it to check that claude.ai shows ${a.email}.` : `Choose the one signed in to claude.ai as ${a.email}. Without it, BeagleTerm cannot switch to this account.`}
              </div>
            </div>
            <span>Switch offers</span>
            <details>
              <summary>At {set.threshold}% used{set.early !== null ? `, and earlier at ${set.early}%` : ''}</summary>
              <div class="offers">
                <label for="{id}-at">Offer at</label>
                <div class="line"><input id="{id}-at" class="sk-input" inputmode="numeric" value={set.threshold} onchange={(e) => percent(e, set, 'threshold')} /><span>% of any of its limits</span></div>
                <label for="{id}-early">Earlier offer</label>
                <div class="line"><input id="{id}-early" class="sk-input" inputmode="numeric" value={set.early ?? ''} onchange={(e) => percent(e, set, 'early')} /><span>% (optional)</span></div>
              </div>
            </details>
          </div>
        </li>
      {/each}
    </ul>
    <p class="sk-hint">An account appears here once Claude Code is signed in to it on a connected host. You can also add one:</p>
    <form class="add" onsubmit={(e) => { e.preventDefault(); add(); }}>
      <input class="sk-input" type="email" placeholder="another@account.com" aria-label="Another account's email" bind:value={adding} />
      <button type="submit" class="sk-btn">Add account</button>
      <button type="button" class="sk-btn sk-btn-quiet" disabled={loading} onclick={() => void refresh()}>{loading ? 'Reading your hosts…' : 'Read again'}</button>
    </form>
    {#if claudeAccounts.error}<p class="sk-error" role="alert">{claudeAccounts.error}</p>{/if}
    {#each Object.entries(s.errors) as [host, why] (host)}<p class="sk-warn">{host}: {why}</p>{/each}
    {#if !s.usageAvailable}
      <p class="sk-hint">BeagleTerm learns how much each account has used from <code>ai-usage</code> (beagle-term-utils), which was not found on a connected host. Without it, nothing is offered by itself.</p>
    {/if}
  {/if}
</SettingGroup>

{#if s}
  <SettingGroup title="Opening the page">
    <SettingRow label="Open the sign-in page by itself" modified={s.settings.openAt !== null}
      onReset={() => void claudeAccounts.save({ ...s.settings, openAt: null })} defaultText="Off"
      description={s.canOpenByItself
        ? 'At this percent the page opens in the next account’s profile without a press, ready for Authorize. While you are typing or using the mouse it waits, and the card says it is ready.'
        : 'At this percent the page is made ready and the card says so. On this system BeagleTerm cannot tell whether you are working, so it never opens the page over you.'}>
      {#snippet control({ labelId, describedBy })}
        <div class="line">
          <Switch checked={s.settings.openAt !== null} labelledBy={labelId} {describedBy}
            onChange={(v) => void claudeAccounts.save({ ...s.settings, openAt: v ? DEFAULT_THRESHOLD : null })} />
          {#if s.settings.openAt !== null}
            <span>at</span>
            <input class="sk-input" inputmode="numeric" aria-label="Percent used at which the page opens by itself" value={s.settings.openAt}
              onchange={(e) => { const n = Math.round(Number(e.currentTarget.value)); if (Number.isFinite(n) && n > 0) void claudeAccounts.save({ ...s.settings, openAt: n }); }} />
            <span>%</span>
          {/if}
        </div>
      {/snippet}
    </SettingRow>
    {#if s.settings.openAt !== null && s.settings.openOnWordOf && s.usageHost && s.usageHost !== s.settings.openOnWordOf}
      <p class="sk-warn">The figures now come from {hostLabelOf(s.usageHost)}, not {hostLabelOf(s.settings.openOnWordOf)}, so no page opens by itself. Turn this off and on to go by the new ones.</p>
    {/if}
  </SettingGroup>
  <p class="sk-hint">
    BeagleTerm never presses Authorize for you. It reads only the names of your browser's profiles, and asks Claude Code who is
    signed in; it never opens a sign-in, a cookie or a password. A sign-in lasts 30 days.
  </p>
{/if}

<style>
  .accounts { list-style: none; margin: 0; padding: 0; }
  .accounts li { padding: 14px 0; border-bottom: 1px solid color-mix(in srgb, var(--border) 50%, transparent); }
  .who { display: flex; flex-direction: column; gap: 1px; overflow-wrap: anywhere; }
  .fields { display: grid; grid-template-columns: minmax(8rem, max-content) minmax(0, 1fr); gap: 8px 16px; align-items: baseline; margin-top: 10px; font-size: 0.92em; }
  .line { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  .line .sk-select { flex: 1 1 12rem; max-width: 18rem; }
  .line .sk-input { width: 4rem; text-align: right; }
  summary { cursor: pointer; }
  .offers { display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 8px 16px; align-items: baseline; margin-top: 8px; }
  .add { display: flex; flex-wrap: wrap; gap: 8px; margin: 14px 0 6px; }
  .add .sk-input { flex: 1 1 14rem; }
  @media (max-width: 560px) { .fields { grid-template-columns: minmax(0, 1fr); gap: 4px; } }
</style>
