<script lang="ts">
  /**
   * The HTTP client: an editable request and its last response, as an `httpRequest` widget panel
   * (opened by `bctl http` / the MCP `http_request` tool, or restored with its desktop). A typed
   * curl never lands here: it runs the real program. It decides nothing about a request: parsing,
   * sending, copy-as-curl, variables, secrets and which credentials a persisted definition loses are
   * the daemon's (`http.*` on the panel's host). It edits a definition, renders a reply, says which
   * typed credentials came back blank, and hands the panel store its data so the binding persists.
   */
  import { count } from '$lib/utils/formats.svelte';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import { onMount, untrack } from 'svelte';
  import HttpJsonNode from './HttpJsonNode.svelte';
  import {
    applyDisplayUrl, displayUrl, formatCurl, historyEntry, listCollections,
    listEnvironments, listHistory, normalizePanelData, saveRequest, sendHttp, withoutRedactionMarks,
    type HttpCollection, type HttpEnvironment, type HttpHistoryEntry, type HttpKeyValue, type HttpPanelClient, type HttpPanelData,
    type HttpRequestSpec, type HttpResponseView
  } from '$lib/stores/http-client';

  interface Props {
    data: Record<string, unknown>;
    /** The panel's client: every call goes to the panel's host. */
    client: HttpPanelClient;
    connected?: boolean;
    onData?: OnPanelData;
  }

  let { data, client, connected = true, onData }: Props = $props();

  // Read once at mount; later replacements arrive through the effect below.
  const { initial, first } = untrack(() => ({ initial: normalizePanelData(data), first: data }));
  const http = $derived(client);

  let request = $state<HttpRequestSpec>(initial.request);
  let response = $state<HttpResponseView | null>(initial.response ?? null);
  let seen: Record<string, unknown> = first;
  let emitted: Record<string, unknown> | null = null;

  // A panel's data can be replaced from outside (its restore lands after mount). Our own echo is not that.
  $effect.pre(() => {
    const next = data;
    if (next === seen || next === emitted) return;
    seen = next;
    const fresh = normalizePanelData(next);
    request = fresh.request;
    response = fresh.response ?? null;
  });

  let tab = $state<'params' | 'headers' | 'body' | 'auth' | 'options'>('params');
  let responseTab = $state<'pretty' | 'raw' | 'headers'>('pretty');
  let sending = $state<AbortController | null>(null);
  let notice = $state<string | null>(null);
  let includeCredentials = $state(false);
  let environments = $state<HttpEnvironment[]>([]);
  let environment = $state<string>('');
  /** The picked environment's variables whose value belongs in a secret: the host marks them and gives no value. */
  const toSecrets = $derived(environments.find((e) => e.name === environment)?.variables.filter((v) => v.redacted).map((v) => v.name) ?? []);
  let side = $state<'none' | 'history' | 'collections'>('none');
  let history = $state<HttpHistoryEntry[]>([]);
  let collections = $state<HttpCollection[]>([]);
  let saveName = $state('');
  let saveCollectionName = $state('');

  let destroyed = false;
  let persistTimer: ReturnType<typeof setTimeout> | null = null;
  let noticeTimer: ReturnType<typeof setTimeout> | null = null;

  const METHODS = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'OPTIONS'];

  function snapshot(): HttpPanelData {
    return { request: $state.snapshot(request) as HttpRequestSpec, response: response ? ($state.snapshot(response) as HttpResponseView) : null };
  }

  /** Every edit: (debounced) give the panel its data, which the panel store keeps and persists. */
  function changed(): void {
    const snap = snapshot();
    if (!onData) return;
    if (persistTimer !== null) clearTimeout(persistTimer);
    persistTimer = setTimeout(() => {
      persistTimer = null;
      if (destroyed) return;
      emit(snap);
    }, 400);
  }

  function emit(snap: HttpPanelData): void {
    const next = { request: snap.request, response: snap.response } as Record<string, unknown>;
    emitted = next;
    // Newer than a restored panel's refill that is still out: that one has the request before the edit.
    onData?.(next, { asked: nextRead() });
  }

  function edit(mutate: (r: HttpRequestSpec) => void): void {
    mutate(request);
    changed();
  }

  function flash(message: string, ms = 2500): void {
    notice = message;
    if (noticeTimer !== null) clearTimeout(noticeTimer);
    noticeTimer = setTimeout(() => { if (!destroyed) notice = null; }, ms);
  }

  async function send(): Promise<void> {
    if (sending || !request.url.trim()) return;
    const controller = new AbortController();
    sending = controller;
    const outcome = await sendHttp(http, snapshot().request, environment || null, controller.signal);
    if (destroyed) return;
    if (sending === controller) sending = null;
    if (outcome.ok) {
      response = outcome.value.response;
      // Sent: whatever the user re-entered (or chose not to) is what they meant.
      if (request.redactedFields?.length) request = withoutRedactionMarks(request);
    } else if (outcome.error.code === 'aborted') {
      flash('Cancelled');
    } else {
      response = { status: 0, elapsedMs: 0, sizeBytes: 0, headers: [], bodyTruncated: false, insecure: request.insecure, credentialsWithheld: false, error: outcome.error.message };
    }
    changed();
    if (persistTimer !== null) { clearTimeout(persistTimer); persistTimer = null; emit(snapshot()); }
  }

  function cancel(): void {
    sending?.abort();
    sending = null;
  }

  async function copyCurl(): Promise<void> {
    const outcome = await formatCurl(http, snapshot().request, includeCredentials);
    if (destroyed) return;
    if (!outcome.ok) { flash(outcome.error.message); return; }
    await copy(outcome.value, includeCredentials ? 'Copied curl (with credentials)' : 'Copied curl');
  }

  async function copy(text: string, done: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(text);
      flash(done);
    } catch {
      flash('Clipboard unavailable');
    }
  }

  async function openSide(which: 'history' | 'collections'): Promise<void> {
    side = side === which ? 'none' : which;
    if (side === 'history') {
      const outcome = await listHistory(http, 50);
      if (!destroyed && outcome.ok) history = outcome.value;
    } else if (side === 'collections') {
      const outcome = await listCollections(http);
      if (destroyed) return;
      if (outcome.ok) {
        collections = outcome.value.items;
        if (outcome.value.problem) flash(outcome.value.problem);
      } else flash(outcome.error.message);
    }
  }

  async function loadHistory(entry: HttpHistoryEntry): Promise<void> {
    const outcome = await historyEntry(http, entry.id);
    if (destroyed) return;
    if (!outcome.ok || !outcome.value) { flash(outcome.ok ? 'That request was too large to keep' : outcome.error.message); return; }
    request = outcome.value;
    changed();
  }

  function loadItem(item: { request: HttpRequestSpec }): void {
    request = normalizePanelData({ request: item.request }).request;
    changed();
  }

  async function saveToCollection(): Promise<void> {
    const name = saveName.trim();
    const collectionName = saveCollectionName.trim();
    if (!name || !collectionName) { flash('Name the request and its collection'); return; }
    const outcome = await saveRequest(http, collectionName, { id: '', name, folder: '', request: snapshot().request });
    if (destroyed) return;
    if (!outcome.ok) { flash(outcome.error.message); return; }
    const blanked = outcome.value.redacted?.length
      ? ` without typed credentials (${outcome.value.redacted.join(', ')}); use {{secret:NAME}} to keep one`
      : '';
    flash(outcome.value.preserved
      ? `Saved${blanked}; the unreadable file was kept as ${outcome.value.preserved}`
      : `Saved${blanked}`, blanked ? 8000 : 2500);
    side = 'none';
    await openSide('collections');
  }

  function addRow(rows: HttpKeyValue[]): void {
    rows.push({ name: '', value: '', enabled: true });
    changed();
  }

  function removeRow(rows: HttpKeyValue[], index: number): void {
    rows.splice(index, 1);
    changed();
  }

  const prettyBody = $derived.by(() => {
    const body = response?.body;
    if (!body) return null;
    const type = response?.contentType ?? '';
    if (!/json/i.test(type) && !/^\s*[[{]/.test(body)) return null;
    try { return { value: JSON.parse(body) as unknown }; } catch { return null; }
  });

  const statusClass = $derived(
    !response || response.status === 0 ? 'status-error'
      : response.status < 300 ? 'status-ok'
      : response.status < 400 ? 'status-redirect' : 'status-error'
  );

  function formatSize(bytes: number): string {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${count(bytes / 1024, 1)} KB`;
    return `${count(bytes / 1024 / 1024, 1)} MB`;
  }

  /** Read again on each pick: environments.json is edited by hand while the panel is open. */
  async function loadEnvironments(): Promise<void> {
    const outcome = await listEnvironments(http);
    if (!destroyed && outcome.ok) environments = outcome.value.items;
  }

  onMount(() => {
    void loadEnvironments();
    return () => {
      destroyed = true;
      // A pending edit is handed over rather than dropped; the panel store outlives this component.
      if (persistTimer !== null) { clearTimeout(persistTimer); emit(snapshot()); }
      if (noticeTimer !== null) clearTimeout(noticeTimer);
      sending?.abort();
    };
  });
</script>

{#snippet kvTable(rows: HttpKeyValue[], label: string, testid: string)}
  <table class="kv" data-testid={`http-${testid}`}>
    <tbody>
      {#each rows as row, i (i)}
        <tr>
          <td><input type="checkbox" bind:checked={row.enabled} onchange={changed} aria-label="Enabled" /></td>
          <td><input class="kv-name" data-testid={`http-${testid}-name`} placeholder="name" bind:value={row.name} oninput={changed} /></td>
          <td><input class="kv-value" class:needs-reentry={row.redacted && !row.value} data-testid={`http-${testid}-value`} placeholder={row.redacted ? 're-enter (not kept when saved)' : 'value'} bind:value={row.value} oninput={changed} /></td>
          <td><button type="button" class="icon" title="Remove" onclick={() => removeRow(rows, i)}>×</button></td>
        </tr>
      {/each}
    </tbody>
  </table>
  <button type="button" class="link" data-testid={`http-add-${testid}`} onclick={() => addRow(rows)}>+ {label}</button>
{/snippet}

<div class="widget http-client" data-testid="http-widget" class:frozen={!connected}>
  <div class="request-line">
    <select class="method" data-testid="http-method" bind:value={request.method} onchange={changed}>
      {#each METHODS as m (m)}<option value={m}>{m}</option>{/each}
      {#if !METHODS.includes(request.method)}<option value={request.method}>{request.method}</option>{/if}
    </select>
    <input
      class="url"
      data-testid="http-url"
      placeholder="https://…"
      value={displayUrl(request)}
      oninput={(e) => { request = applyDisplayUrl(request, (e.currentTarget as HTMLInputElement).value); changed(); }}
      onkeydown={(e) => { if (e.key === 'Enter') { e.preventDefault(); void send(); } }}
    />
    {#if environments.length}
      <select class="env" data-testid="http-environment" title="Environment ({'{{var}}'} substitution)" bind:value={environment} onchange={loadEnvironments}>
        <option value="">No environment</option>
        {#each environments as e (e.name)}<option value={e.name}>{e.name}</option>{/each}
      </select>
    {/if}
    {#if sending}
      <button type="button" class="primary" data-testid="http-cancel" onclick={cancel}>Cancel</button>
    {:else}
      <button type="button" class="primary" data-testid="http-send" disabled={!connected || !request.url.trim()} onclick={send}>Send</button>
    {/if}
  </div>
  {#if request.redactedFields?.length}
    <div class="redacted" data-testid="http-redacted">
      Re-enter {request.redactedFields.join(', ')}: typed credentials are not kept when this panel is saved.
      Use <code>{'{{secret:NAME}}'}</code> to keep one.
    </div>
  {/if}
  {#if toSecrets.length}
    <div class="redacted" data-testid="http-environment-secrets">
      Move {toSecrets.join(', ')} out of environment {environment}: store the value in Settings &gt; Secrets, then set
      the variable to <code>{'{{secret:NAME}}'}</code>.
    </div>
  {/if}
  {#if request.insecure}
    <div class="insecure" data-testid="http-insecure">TLS certificate checks are OFF for this request (-k)</div>
  {/if}

  <div class="tabs" role="tablist">
    {#each [['params', `Params${request.query.length ? ` (${request.query.length})` : ''}`], ['headers', `Headers${request.headers.length ? ` (${request.headers.length})` : ''}`], ['body', 'Body'], ['auth', 'Auth'], ['options', 'Options']] as [id, label] (id)}
      <button type="button" role="tab" class:active={tab === id} data-testid={`http-tab-${id}`} onclick={() => (tab = id as typeof tab)}>{label}</button>
    {/each}
  </div>

  <div class="tab-body">
    {#if tab === 'params'}
      {@render kvTable(request.query, 'param', 'param')}
    {:else if tab === 'headers'}
      {@render kvTable(request.headers, 'header', 'header')}
    {:else if tab === 'body'}
      <div class="modes">
        {#each ['none', 'raw', 'json', 'form', 'multipart'] as mode (mode)}
          <label><input type="radio" name="body-mode" value={mode} bind:group={request.body.mode} onchange={changed} /> {mode === 'form' ? 'form-urlencoded' : mode}</label>
        {/each}
      </div>
      {#if request.body.mode === 'raw' || request.body.mode === 'json'}
        {#if request.body.mode === 'raw'}
          <input class="content-type" placeholder="Content-Type" value={request.body.contentType ?? ''} oninput={(e) => edit((r) => { r.body.contentType = (e.currentTarget as HTMLInputElement).value || null; })} />
        {/if}
        <textarea data-testid="http-body" rows="6" value={request.body.text ?? ''} oninput={(e) => edit((r) => { r.body.text = (e.currentTarget as HTMLTextAreaElement).value; })}></textarea>
      {:else if request.body.mode === 'form' || request.body.mode === 'multipart'}
        {@render kvTable(request.body.fields, 'field', 'field')}
      {/if}
    {:else if tab === 'auth'}
      <select data-testid="http-auth-type" bind:value={request.auth.type} onchange={changed}>
        <option value="none">No auth</option>
        <option value="bearer">Bearer token</option>
        <option value="basic">Basic</option>
        <option value="apiKey">API key</option>
      </select>
      <p class="hint">Use <code>{'{{secret:NAME}}'}</code> to send a BeagleTerm secret; it is resolved on the host and never stored or shown.</p>
      {#if request.auth.type === 'bearer'}
        <input type="password" placeholder="token" value={request.auth.token ?? ''} oninput={(e) => edit((r) => { r.auth.token = (e.currentTarget as HTMLInputElement).value; })} />
      {:else if request.auth.type === 'basic'}
        <input placeholder="username" value={request.auth.username ?? ''} oninput={(e) => edit((r) => { r.auth.username = (e.currentTarget as HTMLInputElement).value; })} />
        <input type="password" placeholder="password" value={request.auth.password ?? ''} oninput={(e) => edit((r) => { r.auth.password = (e.currentTarget as HTMLInputElement).value; })} />
      {:else if request.auth.type === 'apiKey'}
        <input placeholder="key name" value={request.auth.keyName ?? ''} oninput={(e) => edit((r) => { r.auth.keyName = (e.currentTarget as HTMLInputElement).value; })} />
        <input type="password" placeholder="value" value={request.auth.keyValue ?? ''} oninput={(e) => edit((r) => { r.auth.keyValue = (e.currentTarget as HTMLInputElement).value; })} />
        <select value={request.auth.keyIn ?? 'header'} onchange={(e) => edit((r) => { r.auth.keyIn = (e.currentTarget as HTMLSelectElement).value as 'header' | 'query'; })}>
          <option value="header">in a header</option>
          <option value="query">in the query</option>
        </select>
      {/if}
    {:else}
      <label><input type="checkbox" data-testid="http-opt-insecure" bind:checked={request.insecure} onchange={changed} /> Skip TLS certificate checks (-k)</label>
      <label><input type="checkbox" bind:checked={request.followRedirects} onchange={changed} /> Follow redirects (-L)</label>
      <label><input type="checkbox" bind:checked={request.compressed} onchange={changed} /> Ask for compression (--compressed)</label>
      <label><input type="checkbox" bind:checked={request.failOnError} onchange={changed} /> Fail on HTTP errors (-f)</label>
      <label>Timeout (s) <input type="number" min="0" class="timeout" value={request.timeoutSeconds ?? ''} oninput={(e) => edit((r) => { const v = parseFloat((e.currentTarget as HTMLInputElement).value); r.timeoutSeconds = Number.isFinite(v) && v > 0 ? v : null; })} /></label>
    {/if}
  </div>

  <div class="actions">
    <button type="button" data-testid="http-copy-curl" onclick={copyCurl}>Copy as curl</button>
    <label class="small"><input type="checkbox" bind:checked={includeCredentials} /> include credentials</label>
    <button type="button" onclick={() => openSide('history')} class:active={side === 'history'}>History</button>
    <button type="button" data-testid="http-collections" onclick={() => openSide('collections')} class:active={side === 'collections'}>Collections</button>
    {#if notice}<span class="notice" data-testid="http-notice">{notice}</span>{/if}
  </div>

  {#if side === 'history'}
    <ul class="side-list" data-testid="http-history">
      {#each history as entry (entry.id)}
        <li><button type="button" class="link" onclick={() => loadHistory(entry)}>
          <span class="m">{entry.method}</span> {entry.url} <span class="s">{entry.error ? entry.error : entry.status}</span>
        </button></li>
      {:else}
        <li class="empty">No requests sent from this host yet</li>
      {/each}
    </ul>
  {:else if side === 'collections'}
    <div class="side-list">
      {#each collections as c (c.name)}
        <div class="collection"><strong>{c.name}</strong>
          {#each c.items as item (item.id || item.name)}
            <button type="button" class="link" onclick={() => loadItem(item)}>{item.folder ? `${item.folder}/` : ''}{item.name}</button>
          {/each}
        </div>
      {/each}
      <div class="save-row">
        <input placeholder="request name" data-testid="http-save-name" bind:value={saveName} />
        <input placeholder="collection" data-testid="http-save-collection" bind:value={saveCollectionName} list="http-collections" />
        <datalist id="http-collections">{#each collections as c (c.name)}<option value={c.name}></option>{/each}</datalist>
        <button type="button" data-testid="http-save" onclick={saveToCollection}>Save</button>
      </div>
    </div>
  {/if}

  {#if response}
    <div class="response" data-testid="http-response">
      <div class="status-line">
        {#if response.status > 0}
          <span class={`status ${statusClass}`} data-testid="http-status">{response.status} {response.statusText ?? ''}</span>
        {:else}
          <span class="status status-error" data-testid="http-status">Failed</span>
        {/if}
        <span class="meta">{Math.round(response.elapsedMs)} ms</span>
        <span class="meta">{formatSize(response.sizeBytes)}</span>
        {#if response.insecure}<span class="badge warn" title="Sent without TLS certificate checks">insecure</span>{/if}
        {#if response.credentialsWithheld}<span class="badge" title="A redirect left the origin, so credentials were not sent on">credentials withheld on redirect</span>{/if}
        {#if response.body}
          <button type="button" class="link right" data-testid="http-copy-body" onclick={() => copy(response?.body ?? '', 'Copied body')}>Copy body</button>
        {/if}
      </div>
      {#if response.error}
        <div class="error" data-testid="http-error">{response.error}</div>
      {/if}
      <div class="tabs">
        <button type="button" class:active={responseTab === 'pretty'} onclick={() => (responseTab = 'pretty')}>Pretty</button>
        <button type="button" class:active={responseTab === 'raw'} onclick={() => (responseTab = 'raw')}>Raw</button>
        <button type="button" class:active={responseTab === 'headers'} onclick={() => (responseTab = 'headers')}>Headers ({response.headers.length})</button>
      </div>
      <div class="response-body" data-testid="http-response-body">
        {#if responseTab === 'headers'}
          <table class="kv readonly">
            <tbody>{#each response.headers as h, i (i)}<tr><td class="hn">{h.name}</td><td>{h.value}</td></tr>{/each}</tbody>
          </table>
        {:else if responseTab === 'pretty' && prettyBody}
          <div class="json"><HttpJsonNode value={prettyBody.value} /></div>
        {:else if /^image\//i.test(response.contentType ?? '') && responseTab === 'pretty'}
          <div class="empty">Image response ({response.contentType}); preview is not available for binary bodies.</div>
        {:else}
          <pre>{response.body ?? ''}</pre>
        {/if}
        {#if response.bodyTruncated}<div class="empty">Body truncated for display</div>{/if}
      </div>
    </div>
  {/if}
</div>

<style>
  .http-client { display: flex; flex-direction: column; gap: 6px; font-size: calc(12 * var(--px)); padding: 6px; min-width: 0; }
  .http-client.frozen { opacity: 0.75; }
  .request-line { display: flex; gap: 4px; align-items: center; }
  .request-line .url { flex: 1; min-width: 0; font-family: var(--font-mono, monospace); }
  input, select, textarea { background: var(--bg-tertiary); color: var(--fg-primary); border: 1px solid var(--border-color); border-radius: 3px; padding: 3px 5px; font-size: calc(12 * var(--px)); }
  textarea { width: 100%; font-family: var(--font-mono, monospace); box-sizing: border-box; }
  button { background: var(--bg-tertiary); color: var(--fg-primary); border: 1px solid var(--border-color); border-radius: 3px; padding: 3px 8px; cursor: pointer; font-size: calc(12 * var(--px)); }
  button:disabled { opacity: 0.5; cursor: default; }
  button.primary { background: var(--accent); color: var(--bg-primary); border-color: var(--accent); }
  button.link, button.icon { background: none; border: none; padding: 2px 4px; color: var(--accent); }
  button.active { border-color: var(--accent); }
  .tabs { display: flex; gap: 2px; border-bottom: 1px solid var(--border-color); }
  .tabs button { border: none; border-bottom: 2px solid transparent; border-radius: 0; background: none; }
  .tabs button.active { border-bottom-color: var(--accent); }
  .tab-body { display: flex; flex-direction: column; gap: 4px; }
  .modes { display: flex; gap: 10px; flex-wrap: wrap; }
  .kv { border-collapse: collapse; width: 100%; }
  .kv td { padding: 1px 2px; }
  .kv input.kv-name, .kv input.kv-value { width: 100%; box-sizing: border-box; font-family: var(--font-mono, monospace); }
  .kv.readonly td { font-family: var(--font-mono, monospace); word-break: break-all; }
  .kv .hn { color: var(--accent); white-space: nowrap; }
  .actions { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }
  .small { font-size: calc(11 * var(--px)); color: var(--fg-muted); }
  .notice { color: var(--fg-muted); }
  .insecure, .badge.warn { color: var(--intent-warning); }
  .redacted { color: var(--intent-warning); font-size: 0.85em; padding: 4px 0; }
  .needs-reentry { outline: 1px solid var(--intent-warning); }
  .badge { border: 1px solid currentColor; border-radius: 8px; padding: 0 6px; font-size: calc(11 * var(--px)); color: var(--fg-muted); }
  .side-list { list-style: none; margin: 0; padding: 4px; border: 1px solid var(--border-color); border-radius: 3px; max-height: 200px; overflow: auto; }
  .side-list .m { font-weight: 600; }
  .side-list .s { color: var(--fg-muted); }
  .collection { display: flex; gap: 4px; flex-wrap: wrap; align-items: center; }
  .save-row { display: flex; gap: 4px; margin-top: 4px; }
  .response { border-top: 1px solid var(--border-color); padding-top: 4px; display: flex; flex-direction: column; gap: 4px; }
  .status-line { display: flex; gap: 10px; align-items: center; }
  .status { font-weight: 600; }
  .status-ok { color: var(--intent-success); }
  .status-redirect { color: var(--intent-warning); }
  .status-error { color: var(--intent-error); }
  .meta { color: var(--fg-muted); }
  .right { margin-left: auto; }
  .error { color: var(--intent-error); }
  .response-body { max-height: 400px; overflow: auto; font-family: var(--font-mono, monospace); }
  .response-body pre { margin: 0; white-space: pre-wrap; word-break: break-all; }
  .hint, .empty { color: var(--fg-muted); font-size: calc(11 * var(--px)); margin: 0; }
  .timeout { width: 70px; }
  .content-type { width: 240px; }
</style>
