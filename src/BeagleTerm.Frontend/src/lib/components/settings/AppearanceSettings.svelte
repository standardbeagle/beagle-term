<script lang="ts">
  import { count } from '$lib/utils/formats.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { THEMES } from '$lib/theme/theme.svelte';
  import type { Theme } from '$lib/theme/registry';
  import type { ThemeSlot } from '$lib/theme/slots';
  import { importThemeText, removeCustomTheme, restoreCustomTheme, MAX_THEME_CHARS } from '$lib/theme/custom-themes';
  import {
    MONO_FONTS, UI_FONTS, isFontAvailable, DEFAULT_TYPOGRAPHY,
    FONT_SIZE_MIN, FONT_SIZE_MAX, LINE_HEIGHT_MIN, LINE_HEIGHT_MAX
  } from '$lib/theme/typography';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import CollectionEditor from './kit/CollectionEditor.svelte';
  import TileTitleSettings from './TileTitleSettings.svelte';
  import RadioList from './kit/RadioList.svelte';
  import { motion, type MotionPreference } from '$lib/stores/motion.svelte';

  const TIER_WORDS = { full: 'full motion', calm: 'calm (lit, nothing moving)', static: 'still icons' } as const;
  /** What Auto chose right now, and why: the host's answer (MotionTierDecider), never the page's guess. */
  const autoNow = $derived(motion.tier
    ? `Now: ${TIER_WORDS[motion.tier]}${motion.reasons.length > 0 ? ` — ${motion.reasons.join(', ')}` : ''}.${motion.tier === 'full' ? '' : ' Always animate keeps every ring moving whatever the machine says.'}`
    : '');

  // THEMES is a plain array that import/remove mutate; the pane renders a copy refreshed after each change.
  let themeList = $state<Theme[]>([...THEMES]);
  const builtIn = $derived(themeList.filter((t) => !t.id.startsWith('custom-')));
  const imported = $derived(themeList.filter((t) => t.id.startsWith('custom-')));
  let importError = $state<string | null>(null);
  let fileInput: HTMLInputElement | undefined = $state();

  // Probed once per open: the installed font set does not change while Settings is up.
  const monoFonts = MONO_FONTS.map((f) => ({ ...f, available: isFontAvailable(f.probe) }));
  const uiFonts = UI_FONTS.map((f) => ({ ...f, available: isFontAvailable(f.probe) }));
  const typography = $derived(settingsStore.typography);

  /** Stacks are compared, not families: two entries can share a probe font. No match = a typed stack. */
  function selectedFontId(stack: string, choices: { id: string; stack: string }[]): string {
    return choices.find((c) => c.stack === stack)?.id ?? 'custom';
  }
  const monoChoice = $derived(selectedFontId(typography.monoFamily, monoFonts));
  const uiChoice = $derived(selectedFontId(typography.uiFamily, uiFonts));
  /** The custom-stack field shows only when chosen (or already in use), not as a second control for every user. */
  let wantCustomMono = $state(false);
  const showCustomMono = $derived(wantCustomMono || monoChoice === 'custom');
  const defaultMonoLabel = monoFonts.find((f) => f.stack === DEFAULT_TYPOGRAPHY.monoFamily)?.label ?? 'default';
  const defaultUiLabel = uiFonts.find((f) => f.stack === DEFAULT_TYPOGRAPHY.uiFamily)?.label ?? 'default';
  const themeLabel = (id: string) => (id === 'system' ? 'System' : themeList.find((t) => t.id === id)?.label ?? id);

  async function importThemeFile(e: Event) {
    const input = e.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    if (file.size > MAX_THEME_CHARS) {
      importError = 'That file is too large to be a colour scheme.';
      return;
    }
    const result = importThemeText(await file.text(), file.name.replace(/\.[^.]*$/, ''));
    if ('error' in result) {
      importError = result.error;
      return;
    }
    importError = null;
    themeList = [...THEMES];
    settingsStore.setAppearanceMode(result.theme.id);
  }

  /** Remembered so Undo can also restore it as the active scheme. */
  let removedWasActive = false;
  async function removeTheme(t: Theme): Promise<string | null> {
    removedWasActive = settingsStore.appearanceMode === t.id;
    if (removedWasActive) settingsStore.setAppearanceMode('system');
    removeCustomTheme(t.id);
    themeList = [...THEMES];
    return null;
  }
  async function undoRemoveTheme(t: Theme): Promise<string | null> {
    restoreCustomTheme(t);
    themeList = [...THEMES];
    if (removedWasActive) settingsStore.setAppearanceMode(t.id);
    return null;
  }

  const SWATCH_SLOTS: ThemeSlot[] = ['term-bg', 'term-fg', 'ansi-red', 'ansi-green', 'ansi-yellow', 'ansi-blue', 'ansi-magenta'];
  type SizeKey = 'uiSize' | 'terminalSize' | 'terminalLineHeight';
  const px = (v: number) => `${v}px`;
  const SIZE_ROWS: { key: SizeKey; label: string; min: number; max: number; step: number; fmt: (v: number) => string }[] = [
    { key: 'uiSize', label: 'Interface size', min: FONT_SIZE_MIN, max: FONT_SIZE_MAX, step: 1, fmt: px },
    { key: 'terminalSize', label: 'Terminal size', min: FONT_SIZE_MIN, max: FONT_SIZE_MAX, step: 1, fmt: px },
    { key: 'terminalLineHeight', label: 'Terminal line height', min: LINE_HEIGHT_MIN, max: LINE_HEIGHT_MAX, step: 0.05, fmt: (v) => count(v, 2) },
  ];

  function setRange(key: SizeKey, e: Event) {
    settingsStore.setTypography({ [key]: Number((e.currentTarget as HTMLInputElement).value) });
  }
</script>

{#snippet schemeDesc()}
  <strong>System</strong> follows the OS and keeps following it. Choosing a scheme pins it, so it stays put when the
  OS switches.
{/snippet}

{#snippet importButton()}
  <input bind:this={fileInput} type="file" class="sk-visually-hidden" tabindex="-1" aria-label="Import colour scheme"
    onchange={importThemeFile} />
  <button type="button" class="sk-btn sk-btn-primary sk-add" onclick={() => fileInput?.click()}>Import from file…</button>
{/snippet}

{#snippet importedEmpty()}
  No imported schemes. Import a Ghostty theme file or an iTerm2 <code>.itermcolors</code> file; only the terminal
  colours come across, the window keeps its dark or light look.
{/snippet}

{#snippet themeRow(t: Theme)}
  <div class="theme-row">
    <span class="swatches" aria-hidden="true">
      {#each SWATCH_SLOTS as slot (slot)}<span class="swatch" style:background={t.tokens[slot]}></span>{/each}
    </span>
    <span>{t.label}</span>
    <span class="sk-badge">{t.appearance}</span>
    {#if settingsStore.appearanceMode === t.id}<span class="sk-badge">in use</span>{/if}
  </div>
{/snippet}

<SettingGroup title="Colour scheme">
  <SettingRow
    label="Scheme"
    description={schemeDesc}
    modified={settingsStore.appearanceMode !== 'system'}
    onReset={() => settingsStore.setAppearanceMode('system')}
    defaultText="System"
  >
    {#snippet control({ labelId, describedBy })}
      <select class="sk-select" aria-labelledby={labelId} aria-describedby={describedBy}
        value={settingsStore.appearanceMode} onchange={(e) => settingsStore.setAppearanceMode((e.currentTarget as HTMLSelectElement).value)}>
        <option value="system">System</option>
        <optgroup label="Built in">
          {#each builtIn as t (t.id)}<option value={t.id}>{t.label}</option>{/each}
        </optgroup>
        {#if imported.length > 0}
          <optgroup label="Imported">
            {#each imported as t (t.id)}<option value={t.id}>{t.label}</option>{/each}
          </optgroup>
        {/if}
      </select>
    {/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Imported schemes">
  {#if importError}<div class="sk-error" role="alert">{importError}</div>{/if}
  <CollectionEditor
    items={imported}
    getKey={(t) => t.id}
    noun="scheme"
    itemLabel={(t) => t.label}
    searchText={(t) => t.label}
    empty={importedEmpty}
    addAction={importButton}
    remove={removeTheme}
    undoRemove={undoRemoveTheme}
    row={themeRow}
  />
</SettingGroup>

<SettingGroup title="Fonts">
  <SettingRow
    label="Terminal font"
    description="The terminal, the command input, code and diffs. Must be monospaced: a proportional font misaligns the caret and columns, not just the look."
    modified={typography.monoFamily !== DEFAULT_TYPOGRAPHY.monoFamily}
    onReset={() => { wantCustomMono = false; settingsStore.setTypography({ monoFamily: DEFAULT_TYPOGRAPHY.monoFamily }); }}
    defaultText={defaultMonoLabel}
  >
    {#snippet control({ labelId, describedBy, controlId })}
      <select class="sk-select" aria-labelledby={labelId} aria-describedby={describedBy}
        value={showCustomMono ? 'custom' : monoChoice}
        onchange={(e) => {
          const id = (e.currentTarget as HTMLSelectElement).value;
          if (id === 'custom') { wantCustomMono = true; return; }
          wantCustomMono = false;
          const choice = monoFonts.find((f) => f.id === id);
          if (choice) settingsStore.setTypography({ monoFamily: choice.stack });
        }}>
        {#each monoFonts as font (font.id)}
          <option value={font.id}>{font.label}{font.available ? '' : ' (not installed)'}</option>
        {/each}
        <option value="custom">Custom stack…</option>
      </select>
      {#if showCustomMono}
        <label class="inline" for={controlId}>
          <span class="sk-hint">CSS font stack</span>
          <input id={controlId} class="sk-input mono" value={typography.monoFamily} placeholder="'My Font', Consolas, monospace"
            onchange={(e) => {
              const v = (e.currentTarget as HTMLInputElement).value.trim();
              if (v) settingsStore.setTypography({ monoFamily: v });
            }} />
        </label>
      {/if}
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Interface font"
    description="Menus, labels and panels."
    modified={typography.uiFamily !== DEFAULT_TYPOGRAPHY.uiFamily}
    onReset={() => settingsStore.setTypography({ uiFamily: DEFAULT_TYPOGRAPHY.uiFamily })}
    defaultText={defaultUiLabel}
  >
    {#snippet control({ labelId, describedBy })}
      <select class="sk-select" aria-labelledby={labelId} aria-describedby={describedBy} value={uiChoice}
        onchange={(e) => {
          const choice = uiFonts.find((f) => f.id === (e.currentTarget as HTMLSelectElement).value);
          if (choice) settingsStore.setTypography({ uiFamily: choice.stack });
        }}>
        {#each uiFonts as font (font.id)}
          <option value={font.id}>{font.label}{font.available ? '' : ' (not installed)'}</option>
        {/each}
        {#if uiChoice === 'custom'}<option value="custom">Custom</option>{/if}
      </select>
    {/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Sizes" description="The terminal is sized separately from the interface, so a dense terminal can sit beside readable chrome.">
  {#each SIZE_ROWS as r (r.key)}
    <SettingRow
      label={r.label}
      modified={typography[r.key] !== DEFAULT_TYPOGRAPHY[r.key]}
      onReset={() => settingsStore.setTypography({ [r.key]: DEFAULT_TYPOGRAPHY[r.key] })}
      defaultText={r.fmt(DEFAULT_TYPOGRAPHY[r.key])}
    >
      {#snippet control({ labelId })}
        <div class="range">
          <input type="range" min={r.min} max={r.max} step={r.step} value={typography[r.key]} aria-labelledby={labelId}
            aria-valuetext={r.fmt(typography[r.key])} oninput={(e) => setRange(r.key, e)} />
          <output>{r.fmt(typography[r.key])}</output>
        </div>
      {/snippet}
    </SettingRow>
  {/each}
  <SettingRow label="Preview" stacked>
    {#snippet control()}
      <div class="font-preview">
        <div class="preview-ui">Interface text — settings, panels and menus</div>
        <!-- Chosen to expose what differs between coding fonts: l/I/1, O/0, and ligatures on => and !==. -->
        <pre class="preview-mono">illOl1 0O &#123;&#125;[]() =&gt;= !== &lt;-&gt;</pre>
      </div>
    {/snippet}
  </SettingRow>
  <div class="reset-all">
    <span class="sk-hint">Scheme {themeLabel(settingsStore.appearanceMode)}, fonts and sizes back to the shipped defaults.</span>
    <button type="button" class="sk-btn" onclick={() => { wantCustomMono = false; settingsStore.resetAppearance(); }}>
      Reset all appearance
    </button>
  </div>
</SettingGroup>

<SettingGroup title="Motion">
  <SettingRow
    label="Motion"
    description="How much the window moves. Auto turns a working ring for as long as its turn is open (slowly and dimmed while an agent waits on its own background work), keeps rings lit and still on battery, a remote desktop or a busy machine, and shows still icons in power saver, with reduced motion, on a low battery or a hot machine. A ring's hover card says why it is still. Nothing moves while the window is minimized, whatever this says."
    stacked
    modified={settingsStore.motionPreference !== 'auto'}
    onReset={() => settingsStore.setMotionPreference('auto')}
    defaultText="Auto"
  >
    {#snippet control({ labelId, describedBy })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.motionPreference}
        onChange={(v: MotionPreference) => settingsStore.setMotionPreference(v)}
        options={[
          { value: 'auto', label: 'Auto', hint: 'Decided from the machine: power, load, remote desktop and reduced motion' },
          { value: 'always', label: 'Always animate', hint: 'Full motion whatever the machine is doing' },
          { value: 'never', label: 'Never animate', hint: 'Still icons, shaped by state; nothing moves' },
        ]}
      />
      {#if settingsStore.motionPreference === 'auto' && autoNow}
        <div class="sk-hint" data-testid="motion-now">{autoNow}</div>
      {/if}
    {/snippet}
  </SettingRow>
</SettingGroup>

<TileTitleSettings />

<style>
  .theme-row { display: flex; align-items: center; gap: 8px; font-size: 0.92em; }
  .swatches { display: inline-flex; border: 1px solid var(--border); border-radius: 3px; overflow: hidden; }
  .swatch { width: 10px; height: 16px; }
  .inline { display: flex; flex-direction: column; gap: 3px; align-self: stretch; }
  .range { display: flex; align-items: center; gap: 10px; }
  .range output { min-width: 3.5rem; color: var(--text-muted); font-family: var(--font-mono); font-size: 0.85em; }
  .font-preview { border: 1px solid var(--border); border-radius: var(--border-radius); padding: 8px; background-color: var(--surface-base); }
  .preview-ui { font-family: var(--font-ui, inherit); font-size: var(--font-size); color: var(--text-primary); margin-bottom: 6px; }
  .preview-mono { font-family: var(--font-mono); font-size: var(--font-size); color: var(--text-primary); margin: 0; white-space: pre-wrap; }
  .reset-all { display: flex; align-items: center; justify-content: space-between; gap: 12px; padding: 10px 0 0 12px; }
</style>
