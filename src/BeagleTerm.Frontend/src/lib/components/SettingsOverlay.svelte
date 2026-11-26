<script lang="ts">
  import { onMount, tick, untrack } from 'svelte';
  import { playAttentionChime } from '$lib/utils/attention-sound';
  import { settingsStore, type InputPosition, type PsbashrcMode } from '$lib/stores/settings.svelte';
  import type { ClipboardPolicy } from '$lib/utils/osc52';
  import { THEMES } from '$lib/theme/theme.svelte';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  import PreferenceList from './settings/PreferenceList.svelte';
  import SecretsSettings from './settings/SecretsSettings.svelte';
  import { browserOpenPagesIn, OPEN_TARGET_CHOICES, type OpenTarget } from '$lib/stores/browser-preferences.svelte';
  import { importThemeText, removeCustomTheme } from '$lib/theme/custom-themes';
  import {
    MONO_FONTS, UI_FONTS, isFontAvailable,
    FONT_SIZE_MIN, FONT_SIZE_MAX, LINE_HEIGHT_MIN, LINE_HEIGHT_MAX
  } from '$lib/theme/typography';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  // Category nav — grows over time toward a Windows-Terminal-sized surface.
  // Add a category only once it has real settings to show; a visible-but-empty
  // "Coming soon" pane is the first impression of this screen.
  type Category = { id: string; label: string; icon: string };
  const categories: Category[] = [
    { id: 'general', label: 'General', icon: '⚙' },
    { id: 'appearance', label: 'Appearance', icon: '◐' },
    { id: 'privacy', label: 'Privacy', icon: '⛨' },
    // Keys entered once and lent to every host (docs/design/secrets/SPEC.md §8.1).
    { id: 'secrets', label: 'Secrets', icon: '⚿' },
    { id: 'shell', label: 'Shell', icon: '⌫' },
    // Every setting a command or widget contributes (`contributePreference`), searchable.
    { id: 'commands', label: 'Commands & widgets', icon: '⧉' },
  ];

  // Probed once per open rather than per render: document.fonts.check is cheap but not free, and
  // the installed font set does not change while a settings pane is on screen.
  // THEMES is a plain array that import/remove mutate, so the list the pane renders is a copy that
  // is refreshed after each change.
  let themeList = $state([...THEMES]);
  let importError = $state('');
  async function importThemeFile(e: Event) {
    const input = e.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    if (file.size > 256 * 1024) {
      importError = 'That file is too large to be a colour scheme.';
      return;
    }
    const result = importThemeText(await file.text(), file.name.replace(/\.[^.]*$/, ''));
    if ('error' in result) {
      importError = result.error;
      return;
    }
    importError = '';
    themeList = [...THEMES];
    settingsStore.setAppearanceMode(result.theme.id);
  }
  function removeTheme(id: string) {
    if (settingsStore.appearanceMode === id) settingsStore.setAppearanceMode('system');
    removeCustomTheme(id);
    themeList = [...THEMES];
  }

  const monoFonts = MONO_FONTS.map((f) => ({ ...f, available: isFontAvailable(f.probe) }));
  const uiFonts = UI_FONTS.map((f) => ({ ...f, available: isFontAvailable(f.probe) }));

  const typography = $derived(settingsStore.typography);

  /**
   * Match the stored stack back to a listed choice. Stacks are compared, not families: two
   * entries can name the same probe font (Segoe UI appears as both "System UI" and "Segoe UI")
   * and only the full stack distinguishes them. No match means the user typed a custom stack,
   * which the free-text field then shows.
   */
  function selectedFontId(stack: string, choices: { id: string; stack: string }[]): string {
    return choices.find((c) => c.stack === stack)?.id ?? 'custom';
  }
  let active = $state('general');
  let navEl: HTMLElement | undefined = $state();
  let bodyEl: HTMLElement | undefined = $state();
  /** Search over contributed settings; pre-filled when a widget opens Settings at its own. */
  let prefQuery = $state('');

  // Apply each open request — including one made while the screen is already up (a widget's ⚙
  // pressed with Settings open): the request counter is the only dependency.
  $effect.pre(() => {
    void settingsDialog.request;
    untrack(() => {
      if (settingsDialog.category) active = settingsDialog.category;
      if (settingsDialog.query !== undefined) prefQuery = settingsDialog.query;
    });
    if (settingsDialog.query !== undefined) {
      void tick().then(() => bodyEl?.querySelector<HTMLInputElement>('.pref-search')?.focus());
    }
  });

  // Up/Down (and Home/End) move between categories, as in a native settings list.
  function onNavKey(event: KeyboardEvent) {
    const ids = categories.map((c) => c.id);
    const at = ids.indexOf(active);
    const next =
      event.key === 'ArrowDown' ? Math.min(at + 1, ids.length - 1)
      : event.key === 'ArrowUp' ? Math.max(at - 1, 0)
      : event.key === 'Home' ? 0
      : event.key === 'End' ? ids.length - 1
      : at;
    if (next === at && !['Home', 'End'].includes(event.key)) return;
    if (!['ArrowDown', 'ArrowUp', 'Home', 'End'].includes(event.key)) return;
    event.preventDefault();
    active = ids[next];
    navEl?.querySelectorAll<HTMLButtonElement>('.nav-item')[next]?.focus();
  }

  const clipboardChoices: { value: ClipboardPolicy; label: string }[] = [
    { value: 'allow', label: 'Allow' },
    { value: 'ask', label: 'Ask' },
    { value: 'deny', label: 'Deny' },
  ];

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        onClose();
      }
    }
    // Capture phase so xterm/global handlers don't swallow Escape first. A modal holds the keyboard
    // itself: without taking focus, a terminal that had it kept it, and every key the user typed
    // "into Settings" went to the program behind the overlay (terminal-focus.ts).
    window.addEventListener('keydown', onKey, { capture: true });
    (navEl?.querySelector<HTMLButtonElement>('.nav-item.active') ?? navEl?.querySelector<HTMLButtonElement>('.nav-item'))?.focus();
    return () => window.removeEventListener('keydown', onKey, { capture: true });
  });

  function setInputPosition(value: InputPosition) {
    settingsStore.setInputPosition(value);
  }
  function setPsbashrcMode(value: PsbashrcMode) {
    settingsStore.setPsbashrcMode(value);
  }
</script>

{#snippet segmented(label: string, options: { value: string; label: string }[], current: string, choose: (v: string) => void)}
  <div class="segmented" role="radiogroup" aria-label={label}>
    {#each options as o (o.value)}
      <button type="button" role="radio" aria-checked={current === o.value} class:selected={current === o.value} onclick={() => choose(o.value)}>{o.label}</button>
    {/each}
  </div>
{/snippet}

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onclick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
  <div class="settings-card" role="dialog" aria-modal="true" aria-label="Settings">
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <nav class="nav" aria-label="Settings categories" bind:this={navEl} onkeydown={onNavKey}>
      <div class="nav-title">Settings</div>
      {#each categories as cat (cat.id)}
        <button
          type="button"
          class="nav-item"
          class:active={active === cat.id}
          aria-current={active === cat.id ? 'page' : undefined}
          tabindex={active === cat.id ? 0 : -1}
          onclick={() => (active = cat.id)}
        >
          <span class="nav-icon">{cat.icon}</span>
          <span>{cat.label}</span>
        </button>
      {/each}
    </nav>

    <div class="content">
      <header class="content-header">
        <h2>{categories.find((c) => c.id === active)?.label}</h2>
        <button type="button" class="close-btn" onclick={onClose} title="Close (Esc)">&#x2715;</button>
      </header>

      <div class="content-body" bind:this={bodyEl}>
        {#if active === 'general'}
          <section class="field">
            <div class="field-label">Problem report</div>
            <div class="field-desc">
              Build a report of what went wrong, with your user name, paths and tokens hidden by
              default. Nothing is sent; you can read it and save it as a file.
            </div>
            <button type="button" class="report-btn" onclick={() => { onClose(); reportDialog.show(); }}>Report a problem…</button>
          </section>
          <section class="field">
            <div class="field-label">Command input position</div>
            <div class="field-desc">Place the input field at the top or the bottom of the terminal.</div>
            {@render segmented('Command input position', [{ value: 'top', label: 'Top' }, { value: 'bottom', label: 'Bottom' }], settingsStore.inputPosition, (v) => setInputPosition(v as InputPosition))}
          </section>
          <section class="field">
            <div class="field-label">Open web pages in</div>
            <div class="field-desc">
              Where a page opens when a program in a terminal opens one (<code>$BROWSER</code>, a dev
              server's <code>--open</code>, <code>beaglectl open</code>) or you click a link in the
              window. The <strong>system browser</strong> has your sign-ins and passkeys; the
              <strong>BeagleTerm browser</strong> opens a panel on the desktop, with a button to hand
              the page on to the system browser.
            </div>
            {@render segmented('Open web pages in', [...OPEN_TARGET_CHOICES], browserOpenPagesIn.value, (v) => browserOpenPagesIn.set(v as OpenTarget))}
          </section>
          <section class="field">
            <div class="field-label">Agent diagnostics</div>
            <div class="field-desc">
              Report how long an agent has been silent while it owes a reply — "No output from
              the agent for 42s". Useful when a turn looks stuck and you need to tell thinking
              from wedged; noise the rest of the time, so it is off unless you ask for it.
            </div>
            {@render segmented('Agent diagnostics', [{ value: 'off', label: 'Off' }, { value: 'on', label: 'On' }], settingsStore.debugDiagnostics ? 'on' : 'off', (v) => settingsStore.setDebugDiagnostics(v === 'on'))}
          </section>
          <section class="field">
            <div class="field-label">Sound when something needs you</div>
            <div class="field-desc">
              Play a short chime when a terminal or agent starts waiting on you while you are on
              another tab or another window. Off unless you ask for it.
            </div>
            {@render segmented('Sound when something needs you', [{ value: 'off', label: 'Off' }, { value: 'on', label: 'On' }], settingsStore.attentionSound ? 'on' : 'off', (v) => { settingsStore.setAttentionSound(v === 'on'); if (v === 'on') playAttentionChime(); })}
          </section>
        {:else if active === 'appearance'}
          <section class="field">
            <div class="field-label">Colour scheme</div>
            <div class="field-desc">
              <strong>System</strong> follows the OS and keeps following it. Choosing a theme pins
              it, so it stays put when the OS switches.
            </div>
            <div class="segmented">
              <button
                type="button"
                class:selected={settingsStore.appearanceMode === 'system'}
                onclick={() => settingsStore.setAppearanceMode('system')}
              >System</button>
              {#each themeList as theme (theme.id)}
                <button
                  type="button"
                  class:selected={settingsStore.appearanceMode === theme.id}
                  onclick={() => settingsStore.setAppearanceMode(theme.id)}
                >{theme.label}</button>
              {/each}
            </div>
            <div class="field-desc">
              Import a terminal colour scheme from a Ghostty theme file or an iTerm2
              <code>.itermcolors</code> file. Only the terminal colours come across; the rest of the
              window keeps its dark or light look.
            </div>
            <input type="file" aria-label="Import colour scheme" onchange={importThemeFile} />
            {#if importError}<div class="field-desc" role="alert">{importError}</div>{/if}
            {#each themeList.filter((t) => t.id.startsWith('custom-')) as t (t.id)}
              <div class="field-desc">
                {t.label}
                <button type="button" onclick={() => removeTheme(t.id)} aria-label={`Remove ${t.label}`}>Remove</button>
              </div>
            {/each}
          </section>

          <section class="field">
            <div class="field-label">Terminal font</div>
            <div class="field-desc">
              Used for the terminal, the command input, code and diffs. Must be monospaced —
              a proportional font here misaligns the caret and the column arithmetic, not just
              the look.
            </div>
            <select
              class="field-select"
              value={selectedFontId(typography.monoFamily, monoFonts)}
              onchange={(e) => {
                const choice = monoFonts.find((f) => f.id === (e.currentTarget as HTMLSelectElement).value);
                if (choice) settingsStore.setTypography({ monoFamily: choice.stack });
              }}
            >
              {#each monoFonts as font (font.id)}
                <option value={font.id}>{font.label}{font.available ? '' : ' (not installed)'}</option>
              {/each}
              {#if selectedFontId(typography.monoFamily, monoFonts) === 'custom'}
                <option value="custom">Custom</option>
              {/if}
            </select>
            <label class="field-inline">
              <span>Custom stack</span>
              <input
                type="text"
                class="field-input"
                value={typography.monoFamily}
                placeholder="'My Font', Consolas, monospace"
                onchange={(e) => settingsStore.setTypography({
                  monoFamily: (e.currentTarget as HTMLInputElement).value.trim() || typography.monoFamily
                })}
              />
            </label>
          </section>

          <section class="field">
            <div class="field-label">Interface font</div>
            <div class="field-desc">Menus, labels and panels. No monospace requirement here.</div>
            <select
              class="field-select"
              value={selectedFontId(typography.uiFamily, uiFonts)}
              onchange={(e) => {
                const choice = uiFonts.find((f) => f.id === (e.currentTarget as HTMLSelectElement).value);
                if (choice) settingsStore.setTypography({ uiFamily: choice.stack });
              }}
            >
              {#each uiFonts as font (font.id)}
                <option value={font.id}>{font.label}{font.available ? '' : ' (not installed)'}</option>
              {/each}
              {#if selectedFontId(typography.uiFamily, uiFonts) === 'custom'}
                <option value="custom">Custom</option>
              {/if}
            </select>
          </section>

          <section class="field">
            <div class="field-label">Sizes</div>
            <div class="field-desc">
              The terminal is sized separately from the interface, so a dense terminal can sit
              beside readable chrome.
            </div>

            <label class="field-inline">
              <span>Interface</span>
              <input
                type="range"
                min={FONT_SIZE_MIN}
                max={FONT_SIZE_MAX}
                value={typography.uiSize}
                oninput={(e) => settingsStore.setTypography({
                  uiSize: Number((e.currentTarget as HTMLInputElement).value)
                })}
              />
              <output>{typography.uiSize}px</output>
            </label>

            <label class="field-inline">
              <span>Terminal</span>
              <input
                type="range"
                min={FONT_SIZE_MIN}
                max={FONT_SIZE_MAX}
                value={typography.terminalSize}
                oninput={(e) => settingsStore.setTypography({
                  terminalSize: Number((e.currentTarget as HTMLInputElement).value)
                })}
              />
              <output>{typography.terminalSize}px</output>
            </label>

            <label class="field-inline">
              <span>Line height</span>
              <input
                type="range"
                min={LINE_HEIGHT_MIN}
                max={LINE_HEIGHT_MAX}
                step="0.05"
                value={typography.terminalLineHeight}
                oninput={(e) => settingsStore.setTypography({
                  terminalLineHeight: Number((e.currentTarget as HTMLInputElement).value)
                })}
              />
              <output>{typography.terminalLineHeight.toFixed(2)}</output>
            </label>
          </section>

          <section class="field">
            <div class="field-label">Preview</div>
            <div class="font-preview">
              <div class="preview-ui">Interface text — settings, panels and menus</div>
              <!-- Braces are HTML entities: bare {} is a Svelte expression, not literal text.
                   The sample is chosen to expose the things that actually differ between coding
                   fonts — l/I/1 and O/0 confusion, and whether ligatures fire on => and !==. -->
              <pre class="preview-mono">illOl1 0O &#123;&#125;[]() =&gt;= !== &lt;-&gt;</pre>
            </div>
            <button type="button" class="reset-btn" onclick={() => settingsStore.resetAppearance()}>
              Reset appearance to defaults
            </button>
          </section>
        {:else if active === 'privacy'}
          <section class="field">
            <div class="field-label">Programs setting the clipboard</div>
            <div class="field-desc">
              Programs in a terminal, including ones on a remote machine, can copy text to your
              clipboard with an escape sequence (OSC 52). This is how <code>tmux</code> and
              <code>vim</code> copy over SSH, so it is allowed by default. <strong>Ask</strong>
              shows you the text first.
            </div>
            {@render segmented('Programs setting the clipboard', clipboardChoices, settingsStore.clipboardWrite, (v) => settingsStore.setClipboardWrite(v as ClipboardPolicy))}
          </section>
          <section class="field">
            <div class="field-label">Programs reading the clipboard</div>
            <div class="field-desc">
              The same sequence can ask for what you last copied, which could be a password. It is
              answered only if you say so, so the default is <strong>Ask</strong>. <strong>Deny</strong>
              answers with an empty clipboard.
            </div>
            {@render segmented('Programs reading the clipboard', clipboardChoices, settingsStore.clipboardRead, (v) => settingsStore.setClipboardRead(v as ClipboardPolicy))}
          </section>
        {:else if active === 'secrets'}
          <SecretsSettings />
        {:else if active === 'shell'}
          <section class="field">
            <div class="field-label">Default <code>.psbashrc</code></div>
            <div class="field-desc">
              When you open a session on a machine that has no <code>~/.psbashrc</code>, apply a
              default instead. A machine's own <code>~/.psbashrc</code> always takes precedence.
            </div>
            <div class="radio-group">
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'none'}
                  onchange={() => setPsbashrcMode('none')}
                />
                <span>None — only use the target machine's own file</span>
              </label>
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'home'}
                  onchange={() => setPsbashrcMode('home')}
                />
                <span class="radio-text">
                  <span>Use my <code>~/.psbashrc</code> from this machine</span>
                  <span class="radio-hint">
                    Applied only to hosts of the same kind: a Windows <code>~/.psbashrc</code> is not
                    run on a Linux host (WSL, SSH), whose paths and tools differ. Choose a specific
                    file for a default that remote hosts should use too.
                  </span>
                </span>
              </label>
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'path'}
                  onchange={() => setPsbashrcMode('path')}
                />
                <span>Use a specific file&hellip;</span>
              </label>
            </div>
            {#if settingsStore.psbashrcMode === 'path'}
              <input
                type="text"
                class="path-input"
                placeholder="C:\path\to\default.psbashrc"
                value={settingsStore.psbashrcPath}
                oninput={(e) => settingsStore.setPsbashrcPath((e.target as HTMLInputElement).value)}
              />
            {/if}
          </section>
        {:else if active === 'commands'}
          <PreferenceList bind:query={prefQuery} />
        {/if}
      </div>
    </div>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 1000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .settings-card {
    display: flex;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    width: min(820px, 92vw);
    height: min(560px, 86vh);
    overflow: hidden;
  }

  .nav {
    flex: 0 0 200px;
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: 16px 10px;
    background-color: var(--surface-base);
    border-right: 1px solid var(--border);
    overflow-y: auto;
  }

  .nav-title {
    font-size: 0.75em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-subtle);
    padding: 0 8px 8px;
  }

  .nav-item {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 8px 10px;
    background: transparent;
    border: none;
    border-radius: 5px;
    color: var(--text-primary);
    font-size: 0.9em;
    text-align: left;
    cursor: pointer;
  }

  .nav-item:hover {
    background-color: var(--bg-hover);
  }

  .nav-item.active {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .nav-icon {
    width: 18px;
    text-align: center;
    opacity: 0.9;
  }

  .content {
    flex: 1;
    display: flex;
    flex-direction: column;
    min-width: 0;
  }

  .content-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 16px 20px;
    border-bottom: 1px solid var(--border);
  }

  .content-header h2 {
    margin: 0;
    font-size: 1.05em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .close-btn {
    background: transparent;
    border: none;
    color: var(--text-subtle);
    font-size: 1.1em;
    cursor: pointer;
    line-height: 1;
    padding: 4px 6px;
    border-radius: 4px;
  }

  .close-btn:hover {
    background-color: var(--bg-hover);
    color: var(--text-primary);
  }

  .content-body {
    flex: 1;
    overflow-y: auto;
    padding: 20px;
  }

  .field {
    margin-bottom: 28px;
  }

  .field-select,
  .field-input {
    background-color: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: var(--border-radius);
    padding: 6px 8px;
    font-size: 0.95em;
    min-width: 16rem;
  }

  .field-inline {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    margin-top: var(--spacing-sm);
  }

  .field-inline > span {
    min-width: 7rem;
    color: var(--text-muted);
    font-size: 0.9em;
  }

  .field-inline output {
    min-width: 3.5rem;
    color: var(--text-muted);
    font-family: var(--font-mono);
    font-size: 0.85em;
  }

  /* The preview reads the same tokens the rest of the app does, so it cannot drift from the
     real thing — it IS the real thing, rendered small. */
  .font-preview {
    border: 1px solid var(--border);
    border-radius: var(--border-radius);
    padding: var(--spacing-sm);
    background-color: var(--surface-base);
  }

  .preview-ui {
    font-family: var(--font-ui, inherit);
    font-size: var(--font-size);
    color: var(--text-primary);
    margin-bottom: var(--spacing-sm);
  }

  .preview-mono {
    font-family: var(--font-mono);
    font-size: var(--font-size);
    color: var(--text-primary);
    margin: 0;
    white-space: pre-wrap;
    overflow-x: auto;
  }

  .reset-btn {
    margin-top: var(--spacing-sm);
    background: transparent;
    border: 1px solid var(--border);
    border-radius: var(--border-radius);
    color: var(--text-muted);
    padding: 6px 10px;
    cursor: pointer;
  }

  .reset-btn:hover {
    color: var(--text-primary);
    border-color: var(--border-strong);
  }

  .field-label {
    font-size: 0.95em;
    font-weight: 600;
    color: var(--text-primary);
    margin-bottom: 4px;
  }

  .field-desc {
    font-size: 0.85em;
    color: var(--text-subtle);
    margin-bottom: 12px;
    line-height: 1.4;
  }

  code {
    font-family: var(--font-mono, monospace);
    font-size: 0.9em;
    background-color: var(--surface-base);
    padding: 1px 4px;
    border-radius: 3px;
  }

  .segmented {
    display: inline-flex;
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
  }

  .segmented button {
    padding: 6px 18px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-size: 0.9em;
    cursor: pointer;
  }

  .segmented button + button {
    border-left: 1px solid var(--border);
  }

  .segmented button:hover {
    background-color: var(--bg-hover);
  }

  .segmented button.selected {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .radio-group {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .radio {
    display: flex;
    align-items: flex-start;
    gap: 10px;
    font-size: 0.9em;
    color: var(--text-primary);
    cursor: pointer;
  }

  .radio input {
    accent-color: var(--accent);
    margin-top: 2px;
    flex-shrink: 0;
  }

  .radio-text {
    display: flex;
    flex-direction: column;
    gap: 3px;
  }

  .radio-hint {
    font-size: 0.82em;
    color: var(--text-subtle);
    line-height: 1.4;
  }

  .path-input {
    margin-top: 14px;
    width: 100%;
    box-sizing: border-box;
    padding: 8px 10px;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 5px;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
  }

  .path-input:focus {
    outline: none;
    border-color: var(--accent);
  }
</style>
