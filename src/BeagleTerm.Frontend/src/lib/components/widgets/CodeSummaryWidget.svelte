<script lang="ts">
  /**
   * Code Summary panel: what a project (or one module of it) is — languages, size, entry points,
   * modules with their one-line summaries, and the provider's prose. Bound to (session, root)
   * through its client; it never picks a project itself.
   *
   * Narrowing to a module re-fetches through the client and hands the result to the panel
   * (`onData`), which owns `data` and persists the scope as the panel's args — so a restart comes
   * back on the same module, not the whole project.
   */
  import { count } from '$lib/utils/formats.svelte';
  import type { CodeIntelClient } from '$lib/stores/code-intel.svelte';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import { relativeToProject } from '$lib/stores/code-intel.svelte';
  import type { PanelArgs } from '$lib/stores/widget-panel-kinds.svelte';
  import { getConnectionKind, getHostname } from '$lib/utils/source';
  import { readSummaryData } from './code-panels';
  import CodeIntelEmpty from './CodeIntelEmpty.svelte';

  interface Props {
    data: Record<string, unknown>;
    client: CodeIntelClient;
    connected?: boolean;
    onData?: OnPanelData;
    onOpen?: (path: string, line?: number) => void;
    onSpawn?: (kind: string, args: PanelArgs | null) => void;
  }

  let { data, client, connected = true, onData, onOpen, onSpawn }: Props = $props();

  const summary = $derived(readSummaryData(data));
  const root = $derived(client.target?.root ?? summary?.root ?? '');
  const host = $derived.by(() => {
    const sm = client.target?.sessionManagerId;
    return sm && getConnectionKind(sm) !== 'local' ? getHostname(sm) ?? null : null;
  });
  const totalLoc = $derived(Math.max(1, summary?.languages.reduce((s, l) => s + l.loc, 0) ?? 1));
  let busy = $state(false);
  let error = $state<string | null>(null);

  const fmt = (n: number) => (n >= 10_000 ? `${Math.round(n / 1000)}k` : count(n));

  /** Fetch a scope (null = whole project) and hand it to the panel. */
  async function load(path: string | null): Promise<void> {
    if (!connected || busy) return;
    busy = true;
    error = null;
    const asked = nextRead();
    const outcome = await client.summary({ path });
    busy = false;
    if (outcome.ok) onData?.({ ...outcome.value }, { asked });
    else if (outcome.error.code !== 'aborted') error = outcome.error.message;
  }

  // Stable per language name, from the ANSI palette every theme defines for both modes.
  const PALETTE = ['ansi-blue', 'ansi-green', 'ansi-magenta', 'ansi-yellow', 'ansi-cyan', 'ansi-red', 'ansi-bright-blue', 'ansi-bright-green'];
  function colorFor(name: string): string {
    let h = 0;
    for (const c of name) h = (h * 31 + c.charCodeAt(0)) >>> 0;
    return `var(--${PALETTE[h % PALETTE.length]})`;
  }
</script>

<div class="code-summary" aria-busy={busy}>
  {#if !summary}
    <div class="placeholder" role="status">{connected ? 'Loading summary…' : 'No summary loaded.'}</div>
  {:else if !summary.available}
    <CodeIntelEmpty reason={summary.reason} hint={summary.hint} {host} onRetry={connected ? () => load(summary.path) : undefined} />
  {:else}
    <div class="scope">
      {#if summary.path}
        <button type="button" class="crumb" disabled={!connected} onclick={() => load(null)}>← whole project</button>
        <span class="scope-path" title={summary.path}>{relativeToProject(root, summary.path)}</span>
      {/if}
      {#if onSpawn}
        <button
          type="button"
          class="link"
          disabled={!connected}
          onclick={() => onSpawn('codeModules', summary.path ? { path: summary.path } : null)}
        >Module map</button>
      {/if}
    </div>

    <dl class="stats">
      <div><dt>files</dt><dd>{fmt(summary.files)}</dd></div>
      <div><dt>symbols</dt><dd>{fmt(summary.symbols)}</dd></div>
      <div><dt>lines</dt><dd>{fmt(summary.loc)}</dd></div>
    </dl>

    {#if summary.languages.length}
      <div class="lang-bar" role="img" aria-label="Languages by lines of code">
        {#each summary.languages as lang (lang.name)}
          <span class="seg" style:flex-grow={lang.loc / totalLoc} style:background={colorFor(lang.name)} title="{lang.name}: {count(lang.loc)} lines"></span>
        {/each}
      </div>
      <ul class="langs">
        {#each summary.languages as lang (lang.name)}
          <li><span class="swatch" style:background={colorFor(lang.name)}></span>{lang.name}
            <span class="muted">{Math.round((lang.loc / totalLoc) * 100)}% · {lang.files} files</span></li>
        {/each}
      </ul>
    {/if}

    {#if summary.text}
      <p class="prose">{summary.text}</p>
    {/if}

    {#if summary.entryPoints.length}
      <h4>Entry points{#if summary.entryPointConfidence === 'heuristic'}<span class="muted confidence" title="Found by heuristics, not declared by the project">{' '}· guessed</span>{/if}</h4>
      <ul class="rows">
        {#each summary.entryPoints as ep (ep.path + ':' + ep.line + ':' + ep.name)}
          <li>
            <button type="button" class="row" disabled={!onOpen} onclick={() => onOpen?.(ep.path, ep.line)}>
              {#if ep.kind}<span class="badge" title={ep.kind === 'main' ? 'A program entry point' : ep.kind === 'api' ? 'An exported API' : ep.kind}>{ep.kind}</span>{/if}
              <span class="name">{ep.name || relativeToProject(root, ep.path)}</span>
              <span class="muted">{relativeToProject(root, ep.path)}:{ep.line}</span>
            </button>
          </li>
        {/each}
      </ul>
    {/if}

    {#if summary.modules.length}
      <h4>
        Modules{#if summary.moduleCount > summary.modules.length}<span class="confidence">
            · {summary.modules.length} of {summary.moduleCount}</span>{/if}
      </h4>
      <ul class="rows">
        {#each summary.modules as mod (mod.path)}
          <li>
            <button
              type="button"
              class="row module"
              disabled={!connected}
              title="Summarise {mod.path}"
              onclick={() => load(mod.path)}
            >
              <span class="name">{relativeToProject(root, mod.path) || mod.name}</span>
              <span class="muted">{mod.language ? `${mod.language} · ` : ''}{mod.files} files · {fmt(mod.loc)} lines</span>
              {#if mod.summary}<span class="desc">{mod.summary}</span>{/if}
            </button>
          </li>
        {/each}
      </ul>
    {/if}
  {/if}
  {#if error}<div class="error" role="alert">{error}</div>{/if}
</div>

<style>
  .code-summary { display: flex; flex-direction: column; gap: 8px; font-size: 0.85rem; color: var(--text-primary); }
  .placeholder { color: var(--text-muted); padding: 8px 0; }
  .scope { display: flex; align-items: center; gap: 8px; min-height: 1.2em; }
  .scope-path { font-family: var(--font-mono); color: var(--text-muted); overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
  .crumb, .link {
    font: inherit; font-size: 0.78rem; background: none; border: none; padding: 0;
    color: var(--accent); cursor: pointer;
  }
  .link { margin-left: auto; }
  .crumb:disabled, .link:disabled { color: var(--text-subtle); cursor: default; }
  .stats { display: flex; gap: 18px; margin: 0; }
  .stats div { display: flex; flex-direction: column; }
  .stats dt { font-size: 0.7rem; text-transform: uppercase; letter-spacing: 0.04em; color: var(--text-muted); }
  .stats dd { margin: 0; font-size: 1.05rem; font-weight: 600; font-variant-numeric: tabular-nums; }
  .lang-bar { display: flex; height: 6px; border-radius: 3px; overflow: hidden; background: var(--surface-raised); }
  .seg { min-width: 2px; }
  .langs { display: flex; flex-wrap: wrap; gap: 4px 12px; list-style: none; margin: 0; padding: 0; font-size: 0.78rem; }
  .langs li { display: flex; align-items: center; gap: 4px; }
  .swatch { width: 8px; height: 8px; border-radius: 2px; display: inline-block; }
  .muted { color: var(--text-muted); font-size: 0.78rem; }
  .confidence { font-weight: normal; text-transform: none; letter-spacing: 0; }
  .badge {
    flex: none; font-size: 0.68rem; padding: 0 5px; border-radius: 3px;
    background: var(--surface-raised); color: var(--text-muted); border: 1px solid var(--border);
  }
  .prose { margin: 0; white-space: pre-wrap; line-height: 1.45; color: var(--text-primary); }
  h4 { margin: 4px 0 0; font-size: 0.72rem; text-transform: uppercase; letter-spacing: 0.04em; color: var(--text-muted); font-weight: 600; }
  .rows { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; }
  .row {
    display: flex; flex-wrap: wrap; align-items: baseline; gap: 2px 8px; width: 100%;
    padding: 4px 6px; border: none; border-radius: 4px; background: none; font: inherit;
    color: var(--text-primary); text-align: left; cursor: pointer;
  }
  .row:hover:not(:disabled) { background: var(--surface-hover); }
  .row:disabled { cursor: default; }
  .name { font-family: var(--font-mono); font-size: 0.8rem; }
  .desc { flex-basis: 100%; color: var(--text-muted); font-size: 0.78rem; }
  .error { color: var(--intent-error); font-size: 0.78rem; }
</style>
