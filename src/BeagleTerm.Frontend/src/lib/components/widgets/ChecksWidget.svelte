<script lang="ts">
  /**
   * The Checks panel (docs/features/checks.md): one repository's build/test/lint runs on one host, as
   * the daemon recorded them. A row per (kind, tool) with its ring, counts, duration and age; under a
   * row that did not pass, its diagnostics grouped by file (each `file:line` opens the editor there)
   * and its failed tests by name. Rerun runs the recorded command again in its own terminal and cwd.
   *
   * Live from the checks store; the panel's own `data` (a `check:list` reply, re-derived on restore) is
   * only the fallback for a host this window has not listed yet.
   */
  import When from '$lib/components/When.svelte';
  import { onMount } from 'svelte';
  import StateRing from '$lib/components/StateRing.svelte';
  import { checksStore } from '$lib/stores/checks.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import type { ChecksClient } from './checks-panel';
  import {
    agoLabel, checkActivityState, checkStateWords, countsLabel, durationLabel, groupDiagnostics, latestPerTool, locationLabel,
    openPathFor, parseCheckRun, relativeToRoot, samePath, type CheckRun
  } from '$lib/utils/checks';
  import { outcomeTone } from '$lib/utils/run-outcome';

  interface Props {
    data: Record<string, unknown>;
    client: ChecksClient;
    connected?: boolean;
    onData?: (data: Record<string, unknown>) => void;
    onOpen?: (path: string, line?: number) => void;
  }

  let { data, client, connected = true, onOpen }: Props = $props();

  const target = $derived(client.target);
  const live = $derived(checksStore.forRepo(target?.sessionManagerId, target?.repoPath));
  const fallback = $derived(
    (Array.isArray(data?.runs) ? data.runs : [])
      .map(parseCheckRun)
      .filter((r): r is CheckRun => !!r && samePath(r.repoRoot ?? r.cwd, target?.repoPath))
  );
  const rows = $derived(latestPerTool(live.length ? live : fallback));

  // "2m ago" ages while the panel is open.
  let now = $state(Date.now());
  onMount(() => {
    const ticker = setInterval(() => (now = Date.now()), 15_000);
    return () => clearInterval(ticker);
  });

  let expanded = $state<Record<string, boolean>>({});
  let rerunError = $state<Record<string, string>>({});
  const key = (r: CheckRun) => `${r.kind}\u001f${r.tool}`;
  const isOpen = (r: CheckRun) => expanded[key(r)] ?? r.state === 'failed';

  async function rerun(r: CheckRun) {
    rerunError = { ...rerunError, [key(r)]: '' };
    const result = await desktopStore.rerunCheck(r);
    if (!result.ok) rerunError = { ...rerunError, [key(r)]: result.message };
  }

  function open(r: CheckRun, file: string, line?: number | null) {
    onOpen?.(openPathFor(file, r), line ?? undefined);
  }
</script>

<div class="checks-widget" class:frozen={!connected} data-testid="checks-widget">
  {#if rows.length === 0}
    <div class="empty">No builds, tests or lints seen in this repository yet.</div>
  {/if}
  {#each rows as r (key(r))}
    <section class="check-row" data-kind={r.kind} data-state={r.state} data-tone={outcomeTone(r.outcome)} data-testid="check-row">
      <header>
        <StateRing state={checkActivityState(r)} label="{r.kind} {checkStateWords(r.state)}" />
        <button class="name" type="button" onclick={() => (expanded = { ...expanded, [key(r)]: !isOpen(r) })}
          aria-expanded={isOpen(r)}>
          <span class="kind">{r.kind}</span>
          <span class="tool">{r.tool}</span>
        </button>
        <span class="counts" data-testid="check-counts">{countsLabel(r)}</span>
        <span class="meta">
          {#if r.durationMs != null}<span>{durationLabel(r.durationMs)}</span>{/if}
          <When at={r.endedAt ?? r.startedAt}>{agoLabel(r.endedAt ?? r.startedAt, now)}</When>
        </span>
        <button class="rerun" type="button" data-testid="check-rerun" disabled={!connected || r.state === 'running' || !(r.command || r.argv?.length)}
          title={r.command ? `Run again: ${r.command}` : 'Nothing recorded to run'} onclick={() => rerun(r)}>Rerun</button>
      </header>
      {#if rerunError[key(r)]}<div class="error">{rerunError[key(r)]}</div>{/if}
      {#if isOpen(r)}
        {#if r.command}<div class="command" title={r.cwd ?? ''}>{r.command}</div>{/if}
        {#each groupDiagnostics(r.diagnostics) as g (g.file ?? '')}
          <div class="file-group">
            {#if g.file}<div class="file" title={g.file}>{relativeToRoot(g.file, r.repoRoot)}</div>{/if}
            {#each g.diagnostics as d, i (i)}
              <div class="diag" data-severity={d.severity}>
                <span class="sev">{d.severity}</span>
                {#if d.file}
                  <button type="button" class="loc" data-testid="check-diagnostic-location" disabled={!onOpen}
                    onclick={() => open(r, d.file!, d.line)}>{locationLabel(relativeToRoot(d.file, r.repoRoot), d.line, d.col)}</button>
                {/if}
                {#if d.code}<span class="code">{d.code}</span>{/if}
                <span class="msg">{d.message}</span>
              </div>
            {/each}
          </div>
        {/each}
        {#if r.failedTests.length}
          <div class="failed-tests">
            {#each r.failedTests as t, i (i)}
              <div class="failed-test" data-testid="check-failed-test">
                <span class="sev">✗</span>
                {#if t.file}
                  <button type="button" class="loc" disabled={!onOpen} onclick={() => open(r, t.file!, t.line)}>{t.name}</button>
                {:else}
                  <span class="test-name">{t.name}</span>
                {/if}
                {#if t.message}<span class="msg">{t.message}</span>{/if}
              </div>
            {/each}
          </div>
        {/if}
        {#if r.truncated}<div class="note">More were found than are kept; the counts include them.</div>{/if}
        {#if r.recovered}<div class="note">Recorded before the session server restarted.</div>{/if}
      {/if}
    </section>
  {/each}
</div>

<style>
  .checks-widget { display: flex; flex-direction: column; gap: 4px; font-size: calc(12 * var(--px)); padding: 4px 6px; }
  .checks-widget.frozen { opacity: 0.75; }
  .empty, .note { color: var(--text-muted); padding: 4px 0; }
  .check-row { border-bottom: 1px solid var(--border); padding: 3px 0; }
  header { display: flex; align-items: center; gap: 8px; }
  .name { background: none; border: none; color: inherit; cursor: pointer; display: flex; gap: 6px; padding: 0; font: inherit; }
  .kind { font-weight: 600; }
  .tool { color: var(--text-muted); }
  .counts { flex: 1; }
  /* Failing tests are findings (informative); red only for the machinery's fault, which the daemon names. */
  .check-row[data-state='failed'] .counts { color: var(--intent-info); }
  .check-row[data-tone='alarm'] .counts { color: var(--intent-error); }
  .check-row[data-state='passed'] .counts { color: var(--intent-success); }
  .meta { display: flex; gap: 8px; color: var(--text-muted); }
  .rerun { font: inherit; padding: 1px 8px; cursor: pointer; }
  .command { font-family: var(--font-mono, monospace); color: var(--text-muted); margin: 2px 0 2px 22px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .file-group, .failed-tests { margin-left: 22px; }
  .file { font-family: var(--font-mono, monospace); font-weight: 600; margin-top: 3px; }
  .diag, .failed-test { display: flex; gap: 6px; align-items: baseline; padding: 1px 0; }
  .sev { min-width: 48px; text-transform: lowercase; }
  .diag[data-severity='error'] .sev, .failed-test .sev { color: var(--intent-error); }
  .diag[data-severity='warning'] .sev { color: var(--intent-warning); }
  .loc { background: none; border: none; padding: 0; color: var(--accent); cursor: pointer; font-family: var(--font-mono, monospace); font-size: inherit; }
  .loc:disabled { color: inherit; cursor: default; }
  .code { color: var(--text-muted); }
  .msg { white-space: pre-wrap; word-break: break-word; }
  .error { color: var(--intent-error); margin-left: 22px; }
</style>
