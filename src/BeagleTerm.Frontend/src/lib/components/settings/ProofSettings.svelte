<!--
  Settings > Finished work: what agents hand in with the work they finish, for each host and for single projects, and how much of it a
  host keeps. Each host's session server keeps its own in proof.kdl and decides (docs/features/proof.md).
-->
<script lang="ts">
  import { onMount } from 'svelte';
  import { proofSettings, type ProofSettingsChange, type ProofSettingsHost } from '$lib/stores/proof-settings.svelte';
  import { projectRegistry } from '$lib/stores/project-registry.svelte';
  import { formatBytes } from '$lib/utils/format-bytes';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { PROOF_APPLIES, PROOF_KINDS, PROOF_NAME, WISH_NAME } from '$lib/utils/proof';
  import type { ProofKind, ProofWish, ProofWishes } from '$lib/types/proof';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import { unsaved } from './kit/unsaved.svelte';

  const DEFAULTS: Record<ProofKind, ProofWish> = { video: 'when-it-applies', presentation: 'always', report: 'always', 'press-release': 'when-it-applies' };
  const MODELS = { writer: 'agy:gemini-4-neon-high', reviewer: 'codex:gpt-6.3-astra' };
  const TASK_MB = 300, HOST_GB = 20, DAYS = 90;

  /** Names the user typed and has not saved, by host: a refresh must not take them away. */
  let drafts = $state<Record<string, string>>({});
  let refused = $state<Record<string, string | null>>({});
  /** Counted up when a change is refused: the fields show again what is so. */
  let refusals = $state(0);
  const shown = $derived(proofSettings.hosts.filter((h) => h.result));
  const silent = $derived(proofSettings.hosts.filter((h) => !h.result && h.error));

  onMount(() => {
    const stop = proofSettings.start();
    const forget = unsaved.register({
      label: () => 'the names that are taken out', dirty: () => shown.some(isChanged), discard: () => { drafts = {}; }
    });
    return () => { forget(); stop(); };
  });

  const savedNames = (h: ProofSettingsHost) => h.result!.privateNames.join('\n');
  const isChanged = (h: ProofSettingsHost) => drafts[h.hostKey] !== undefined && drafts[h.hostKey] !== savedNames(h);

  async function set(hostKey: string, change: ProofSettingsChange): Promise<boolean> {
    const no = await proofSettings.set(hostKey, change);
    refused[hostKey] = no;
    if (no) refusals++;
    return !no;
  }
  async function saveNames(hostKey: string) {
    const text = drafts[hostKey];
    if (text === undefined) return;
    // What was typed while it was being saved is a draft still.
    if (await set(hostKey, { privateNames: text.split('\n').map((l) => l.trim()).filter(Boolean) }) && drafts[hostKey] === text) delete drafts[hostKey];
  }

  const projectsOf = (h: ProofSettingsHost) => projectRegistry.all.filter((p) => p.hostKey === h.hostKey && p.offered);
  const nameOf = (h: ProofSettingsHost, key: string) => projectRegistry.all.find((p) => p.hostKey === h.hostKey && p.daemonKey === key)?.name ?? key;
  /** A project starts with what the host wants, as its own: each can then be changed. */
  const add = (h: ProofSettingsHost, key: string) => void set(h.hostKey, { project: { key, wishes: { ...h.result!.wishes } } });
  const change = (h: ProofSettingsHost, key: string, wishes: ProofWishes, kind: ProofKind, to: ProofWish) => void set(h.hostKey, { project: { key, wishes: { ...wishes, [kind]: to } } });
</script>

{#snippet wishes(value: ProofWish, onchange: (to: ProofWish) => void, name: { labelledBy?: string; describedBy?: string; label?: string }, testId: string)}
  {#key refusals}
    <select class="sk-input" {value} aria-labelledby={name.labelledBy} aria-describedby={name.describedBy} aria-label={name.label} data-testid={testId}
      onchange={(e) => onchange(e.currentTarget.value as ProofWish)}>
      {#each Object.entries(WISH_NAME) as [wish, text] (wish)}<option value={wish}>{text}</option>{/each}
    </select>
  {/key}
{/snippet}

{#each shown as host (host.hostKey)}
  {@const s = host.result!}
  {@const key = host.hostKey}
  {@const left = projectsOf(host).filter((p) => !s.projects.some((x) => x.key === p.daemonKey))}
  <SettingGroup title={shown.length > 1 ? `Proof of finished work on ${hostLabelOf(key, host.label)}` : 'Proof of finished work'}
    description="What an agent hands in with work from the backlog when it is finished. You look at it, accept it or send it back. A change counts for agents that start after it.">
    {#if s.problem}<div class="sk-error" role="alert">{s.problem}</div>{/if}
    {#if refused[key]}<div class="sk-error" role="alert" data-testid="proof-settings-refused">{refused[key]}</div>{/if}
    {#each PROOF_KINDS as kind (kind)}
      <SettingRow label={PROOF_NAME[kind]} description={PROOF_APPLIES[kind]} modified={s.wishes[kind] !== DEFAULTS[kind]}
        onReset={() => void set(key, { wishes: { [kind]: DEFAULTS[kind] } })} defaultText={WISH_NAME[DEFAULTS[kind]]}>
        {#snippet control({ labelId, describedBy })}
          {@render wishes(s.wishes[kind], (to) => void set(key, { wishes: { [kind]: to } }), { labelledBy: labelId, describedBy }, `proof-wish-${kind}`)}
        {/snippet}
      </SettingRow>
    {/each}
    <SettingRow stacked label="Projects that want something else" description="What is not set for a project here is as above. Single work can differ again when you add it.">
      {#snippet control({ labelId })}
        {#each s.projects as p (p.key)}
          <div class="project" data-testid="proof-project">
            <strong title={p.key}>{nameOf(host, p.key)}</strong>
            {#each PROOF_KINDS as kind (kind)}
              <span>{PROOF_NAME[kind]}
                {@render wishes(p.wishes[kind] ?? s.wishes[kind], (to) => change(host, p.key, p.wishes, kind, to), { label: `${PROOF_NAME[kind]} for ${nameOf(host, p.key)}` }, `proof-project-${kind}`)}</span>
            {/each}
            <button type="button" class="sk-btn" onclick={() => void set(key, { project: { key: p.key, wishes: {} } })}>Remove</button>
          </div>
        {/each}
        {#if left.length > 0}
          <select class="sk-input" value="" aria-labelledby={labelId} data-testid="proof-add-project" onchange={(e) => { add(host, e.currentTarget.value); e.currentTarget.value = ''; }}>
            <option value="" disabled>Add a project</option>
            {#each left as p (p.daemonKey)}<option value={p.daemonKey}>{p.name}</option>{/each}
          </select>
        {/if}
      {/snippet}
    </SettingRow>
    <SettingRow stacked label="Names to take out" description="One on each line: clients, people, computers. They are taken out of every text that is handed in, as are the values of your stored secrets, this computer's name and your home folder. Pictures and videos can't be searched.">
      {#snippet control({ labelId, describedBy })}
        <textarea class="sk-input" rows="3" spellcheck="false" aria-labelledby={labelId} aria-describedby={describedBy} value={drafts[key] ?? savedNames(host)}
          oninput={(e) => { drafts[key] = e.currentTarget.value; }} data-testid="proof-names"></textarea>
      {/snippet}
      {#snippet footer()}
        {#if isChanged(host)}
          <button type="button" class="sk-btn" onclick={() => void saveNames(key)} data-testid="proof-names-save">Save names</button>
          <button type="button" class="sk-btn" onclick={() => { delete drafts[key]; }}>Discard changes</button>
        {/if}
      {/snippet}
    </SettingRow>
    {#each [{ name: 'writer', label: 'Who writes press releases and summaries' }, { name: 'reviewer', label: 'Who reviews them' }] as const as m (m.name)}
      <SettingRow label={m.label} modified={s[m.name] !== MODELS[m.name]} onReset={() => void set(key, { [m.name]: MODELS[m.name] })} defaultText={MODELS[m.name]}
        description={m.name === 'writer' ? 'As agy:MODEL or codex:MODEL, with the program you have on that computer. It gets the facts with private names taken out. Claude gathers them and does not write the text.' : 'Another model, which checks each claim against the facts.'}>
        {#snippet control({ labelId, describedBy })}
          {#key refusals}<input class="sk-input" type="text" maxlength="90" spellcheck="false" value={s[m.name]} aria-labelledby={labelId} aria-describedby={describedBy} data-testid={`proof-${m.name}`}
            onchange={(e) => void set(key, { [m.name]: e.currentTarget.value.trim() })} />{/key}
        {/snippet}
      </SettingRow>
    {/each}
    <SettingRow label="Room for one task, in MB" modified={s.taskMb !== TASK_MB} onReset={() => void set(key, { taskMb: TASK_MB })} defaultText={`${TASK_MB}`}>
      {#snippet control({ labelId })}
        {#key refusals}<input class="sk-input" type="number" min="10" max="10000" value={s.taskMb} aria-labelledby={labelId} data-testid="proof-task-mb"
          onchange={(e) => void set(key, { taskMb: e.currentTarget.valueAsNumber })} />{/key}
      {/snippet}
    </SettingRow>
    <SettingRow label="Room for all of it, in GB" description={`${formatBytes(s.usedBytes)} are in use. Nothing more is taken once it is full.`} modified={s.hostGb !== HOST_GB}
      onReset={() => void set(key, { hostGb: HOST_GB })} defaultText={`${HOST_GB}`}>
      {#snippet control({ labelId, describedBy })}
        {#key refusals}<input class="sk-input" type="number" min="1" max="10000" value={s.hostGb} aria-labelledby={labelId} aria-describedby={describedBy} data-testid="proof-host-gb"
          onchange={(e) => void set(key, { hostGb: e.currentTarget.valueAsNumber })} />{/key}
      {/snippet}
    </SettingRow>
    <SettingRow label="Videos of work you accepted" description="Only these are ever deleted. Reports and presentations are kept." modified={s.oldVideos !== 'keep'}
      onReset={() => void set(key, { oldVideos: 'keep' })} defaultText="Keep">
      {#snippet control({ labelId, describedBy })}
        {@const days = Number(s.oldVideos)}
        {#key refusals}
          <select class="sk-input" value={days ? 'days' : s.oldVideos} aria-labelledby={labelId} aria-describedby={describedBy} data-testid="proof-old-videos"
            onchange={(e) => void set(key, { oldVideos: e.currentTarget.value === 'days' ? `${DAYS}` : e.currentTarget.value })}>
            <option value="keep">Keep</option>
            <option value="when-full">Delete the oldest when the room is full</option>
            <option value="days">Delete after a number of days</option>
          </select>
          {#if days}
            <input class="sk-input" type="number" min="1" max="3650" value={days} aria-label="Days until a video is deleted" data-testid="proof-old-days"
              onchange={(e) => void set(key, { oldVideos: e.currentTarget.value })} />
          {/if}
        {/key}
      {/snippet}
    </SettingRow>
  </SettingGroup>
{/each}
{#each silent as host (host.hostKey)}
  <p class="muted">{hostLabelOf(host.hostKey, host.label)}: {host.error}</p>
{/each}

<style>
  textarea { width: 100%; box-sizing: border-box; resize: vertical; }
  .project { display: flex; flex-wrap: wrap; align-items: end; gap: 0.5rem 0.9rem; margin-bottom: 0.9rem; }
  .project strong { flex-basis: 100%; overflow-wrap: anywhere; }
  .project span { display: grid; gap: 0.2rem; color: var(--text-muted); }
  .muted { color: var(--text-muted); margin: 0; }
</style>
