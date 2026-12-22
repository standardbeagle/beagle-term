<script lang="ts">
  /**
   * Settings → Appearance → Tile titles: the template each kind of header is drawn from (tile-title.ts), with a live
   * preview on a sample terminal. Two headers, two templates: a terminal's own header (an xterm block, a terminal
   * tile) and a console pane's (the CLI wrapper), which are distinct identities and say distinct things.
   */
  import { settingsStore, type TileTitleKind } from '$lib/stores/settings.svelte';
  import {
    DEFAULT_SHELL_TITLE, DEFAULT_TERMINAL_TITLE, MAX_TILE_TITLE_CHARS, TILE_TITLE_HELP, TILE_TITLE_KEYS, formatTileTitle,
    type TileTitleFacts
  } from '$lib/utils/tile-title';
  import type { TileState } from '$lib/utils/tile-header';
  import TileHeader from '../TileHeader.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';

  const working: TileState = { orb: 'working', word: null, label: 'working', tone: null };
  const atPrompt: TileState = { orb: 'shell', word: null, label: 'at its prompt', tone: null };
  /** The sample the preview draws: a terminal running claude in a repository, on another machine. */
  const SAMPLE: Record<TileTitleKind, TileTitleFacts & { state: TileState }> = {
    terminal: {
      name: 'Deploy panel fix', title: 'Deploy panel fix', agent: 'Claude Code', project: 'beagle-term', branch: 'fix/inbox-reconnect', process: 'claude',
      host: { text: 'devbox', chip: true, title: 'devbox' },
      place: {
        cwd: '/home/dev/work/core/beagle-term/src', project: 'beagle-term', branch: 'fix/inbox-reconnect',
        source: 'foreground', startedIn: null, remoteHost: null, home: '/home/dev', platform: 'Unix'
      },
      state: working
    },
    shell: {
      name: 'pwsh', project: null, branch: null, process: 'pwsh', place: null,
      host: { text: 'devbox', chip: true, title: 'devbox' },
      state: atPrompt
    }
  };
  const ROWS: { kind: TileTitleKind; label: string; description: string; fallback: string }[] = [
    {
      kind: 'terminal', label: 'Terminal header', fallback: DEFAULT_TERMINAL_TITLE,
      description: 'A terminal block (claude, htop, ssh) and a terminal tile: its own project, branch and machine.'
    },
    {
      kind: 'shell', label: 'Console pane header', fallback: DEFAULT_SHELL_TITLE,
      description: "A shell pane. Its directory and branch are on the prompt line, so by default the header does not repeat them."
    }
  ];
  const valueOf = (kind: TileTitleKind) => (kind === 'terminal' ? settingsStore.tileTitleTerminal : settingsStore.tileTitleShell);
</script>

{#snippet placeholders()}
  Placeholders: {#each TILE_TITLE_KEYS as k, i (k)}<code title={TILE_TITLE_HELP[k]}>{`{${k}}`}</code>{i < TILE_TITLE_KEYS.length - 1 ? ' ' : ''}{/each}.
  The first placeholder that has something to show is the title's main text; mark another with <code>*</code>
  (<code>{'{*branch}'}</code>). Text between placeholders is a separator, dropped with an empty piece.
  <code>{'{project}'}</code> shows the folder outside a repository. A title with nothing to show is the name.
{/snippet}

<SettingGroup title="Tile titles" description={placeholders}>
  {#each ROWS as r (r.kind)}
    {@const value = valueOf(r.kind)}
    {@const sample = SAMPLE[r.kind]}
    <SettingRow
      label={r.label}
      description={r.description}
      modified={value !== r.fallback}
      onReset={() => settingsStore.setTileTitle(r.kind, r.fallback)}
      defaultText={r.fallback}
      stacked
    >
      {#snippet control({ labelId, describedBy, controlId })}
        <div class="tt">
          <input id={controlId} class="sk-input mono" data-testid="tile-title-{r.kind}" aria-labelledby={labelId}
            aria-describedby={describedBy} maxlength={MAX_TILE_TITLE_CHARS} spellcheck="false" {value}
            oninput={(e) => settingsStore.setTileTitle(r.kind, (e.currentTarget as HTMLInputElement).value)} />
          <div class="preview tile-row" data-testid="tile-title-preview-{r.kind}" aria-label="Preview">
            <TileHeader title={formatTileTitle(value, sample)} headerState={sample.state} place={sample.place}
              machine={sample.host} nameTitle={sample.name} />
          </div>
        </div>
      {/snippet}
    </SettingRow>
  {/each}
</SettingGroup>

<style>
  .tt { display: flex; flex-direction: column; gap: 6px; align-self: stretch; }
  .preview { border: 1px solid var(--border); border-radius: var(--border-radius); max-width: 520px; pointer-events: none; }
</style>
