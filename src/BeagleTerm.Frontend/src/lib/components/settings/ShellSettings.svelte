<script lang="ts">
  import { settingsStore, type PsbashrcMode } from '$lib/stores/settings.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import RadioList from './kit/RadioList.svelte';

  // The path is committed on change (blur / Enter), not per keystroke: a half-typed path is not
  // a setting, and every keystroke was a stored write.
  let pathDraft = $state(settingsStore.psbashrcPath);
  $effect(() => {
    pathDraft = settingsStore.psbashrcPath;
  });
  const pathMissing = $derived(settingsStore.psbashrcMode === 'path' && !settingsStore.psbashrcPath.trim());
</script>

{#snippet homeLabel()}Use my <code>~/.psbashrc</code> from this machine{/snippet}
{#snippet homeHint()}
  Applied only to hosts of the same kind: a Windows <code>~/.psbashrc</code> is not run on a Linux host (WSL,
  SSH), whose paths and tools differ. Choose a specific file for a default remote hosts should use too.
{/snippet}
{#snippet desc()}
  When a session opens on a machine that has no <code>~/.psbashrc</code>, apply a default instead. A machine's own
  <code>~/.psbashrc</code> always takes precedence.
{/snippet}

<SettingGroup title="Startup">
  <SettingRow
    label="Default .psbashrc"
    description={desc}
    stacked
    modified={settingsStore.psbashrcMode !== 'none'}
    onReset={() => settingsStore.setPsbashrcMode('none')}
    defaultText="None"
  >
    {#snippet control({ labelId, describedBy, controlId })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.psbashrcMode}
        onChange={(v: PsbashrcMode) => settingsStore.setPsbashrcMode(v)}
        options={[
          { value: 'none', label: 'None', hint: "Only the target machine's own file" },
          { value: 'home', label: homeLabel, hint: homeHint },
          { value: 'path', label: 'Use a specific file' },
        ]}
      />
      {#if settingsStore.psbashrcMode === 'path'}
        <div class="path">
          <label for={controlId} class="path-label">File</label>
          <input
            id={controlId}
            class="sk-input mono"
            placeholder="C:\path\to\default.psbashrc"
            bind:value={pathDraft}
            aria-invalid={pathMissing}
            aria-describedby="{controlId}-note"
            onchange={() => settingsStore.setPsbashrcPath(pathDraft.trim())}
          />
          {#if pathMissing}
            <div class="sk-error" id="{controlId}-note">Enter the file's path. Until then no default is applied.</div>
          {:else}
            <div class="sk-hint" id="{controlId}-note">A path on this computer. Saved when you leave the field.</div>
          {/if}
        </div>
      {/if}
    {/snippet}
  </SettingRow>
</SettingGroup>

<style>
  .path { display: flex; flex-direction: column; gap: 4px; margin: 6px 0 0 30px; }
  .path-label { font-size: 0.86em; font-weight: 600; }
  .path :global(.sk-input) { max-width: none; }
</style>
