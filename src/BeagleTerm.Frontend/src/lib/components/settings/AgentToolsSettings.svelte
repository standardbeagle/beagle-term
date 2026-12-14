<!--
  Settings → Agent tools: the MCP servers every /acp agent is given (docs/features/acp-mcp-servers.md).
  BeagleTerm's own server is a switch; the user's servers are a list. A server's keys are BeagleTerm
  secrets named here, never values: the daemon on the agent's host looks each one up when the chat starts.
-->
<script lang="ts">
  import {
    acpBeagletermTools, acpMcpServers, validateServer,
    type AcpMcpServerSetting, type AcpMcpTransport
  } from '$lib/stores/acp-mcp-preferences.svelte';
  import CollectionEditor from './kit/CollectionEditor.svelte';
  import Field from './kit/Field.svelte';
  import Segmented from './kit/Segmented.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Switch from './kit/Switch.svelte';

  interface Draft {
    name: string;
    type: AcpMcpTransport;
    command: string;
    argsText: string;
    secretsText: string;
    url: string;
    headerName: string;
    headerSecret: string;
    headerPrefix: string;
  }

  const transports: { value: AcpMcpTransport; label: string; description: string }[] = [
    { value: 'stdio', label: 'Command', description: 'The agent starts it (every agent can)' },
    { value: 'http', label: 'HTTP', description: 'Given only to agents that support HTTP servers' },
    { value: 'sse', label: 'SSE', description: 'Deprecated by MCP; only agents that support it' },
  ];

  const servers = $derived(acpMcpServers.list);

  const words = (text: string) => text.split(/[\s,]+/).map((w) => w.trim()).filter(Boolean);
  const lines = (text: string) => text.split('\n').map((l) => l.trim()).filter(Boolean);

  function createDraft(): Draft {
    return { name: '', type: 'stdio', command: '', argsText: '', secretsText: '', url: '', headerName: 'Authorization', headerSecret: '', headerPrefix: 'Bearer ' };
  }

  function editDraft(s: AcpMcpServerSetting): Draft {
    const h = s.headers?.[0];
    return {
      name: s.name, type: s.type, command: s.command ?? '', argsText: (s.args ?? []).join('\n'),
      secretsText: (s.secrets ?? []).join(' '), url: s.url ?? '',
      headerName: h?.name ?? 'Authorization', headerSecret: h?.secret ?? '', headerPrefix: h?.prefix ?? (h ? '' : 'Bearer '),
    };
  }

  function toSetting(d: Draft): AcpMcpServerSetting {
    return d.type === 'stdio'
      ? { name: d.name.trim(), type: 'stdio', command: d.command.trim(), args: lines(d.argsText), secrets: words(d.secretsText) }
      : {
          name: d.name.trim(), type: d.type, url: d.url.trim(),
          headers: d.headerSecret.trim()
            ? [{ name: d.headerName.trim(), secret: d.headerSecret.trim(), ...(d.headerPrefix ? { prefix: d.headerPrefix } : {}) }]
            : [],
        };
  }

  function validate(d: Draft, ctx: { mode: 'create' | 'edit'; item: AcpMcpServerSetting | null; submitted: boolean }): Record<string, string> {
    if (!ctx.submitted && !d.name) return {};
    const others = servers.filter((s) => s !== ctx.item);
    const problem = validateServer(toSetting(d), others);
    if (!problem) return {};
    const field = /^Name|named|own server/.test(problem) ? 'name'
      : /command/.test(problem) ? 'command'
      : /URL/.test(problem) ? 'url'
      : d.type === 'stdio' ? 'secrets' : 'header';
    return { [field]: problem };
  }

  async function save(d: Draft, mode: 'create' | 'edit', item: AcpMcpServerSetting | null): Promise<string | null> {
    const next = toSetting(d);
    const list = mode === 'edit' && item ? servers.map((s) => (s === item ? next : s)) : [...servers, next];
    return acpMcpServers.save(list) ? null : 'The list is too long to save.';
  }

  async function remove(item: AcpMcpServerSetting): Promise<string | null> {
    return acpMcpServers.save(servers.filter((s) => s !== item)) ? null : 'Could not save the list.';
  }
</script>

{#snippet ownDesc()}
  Every <code>/acp</code> agent (Antigravity, opencode, Codex, Cursor, Copilot) gets the <code>beagleterm</code>
  MCP server: it can post notices, ask you questions, read and drive terminals and message other agents, and
  what it does is shown as coming from the chat. Setting <code>BEAGLE_AGENT_PLUGIN=off</code> on a host turns it
  off there too.
{/snippet}

<SettingGroup title="BeagleTerm's tools">
  <SettingRow label="Give agent chats BeagleTerm's tools" description={ownDesc}
    modified={acpBeagletermTools.modified} onReset={() => acpBeagletermTools.reset()} defaultText="On">
    {#snippet control({ labelId, describedBy })}
      <Switch checked={acpBeagletermTools.value} labelledBy={labelId} {describedBy}
        onChange={(on) => acpBeagletermTools.set(on)} />
    {/snippet}
  </SettingRow>
</SettingGroup>

{#snippet emptyState()}
  No servers of your own. Agents also load the MCP servers in their own configuration; add one here to give it
  to every agent chat.
{/snippet}

{#snippet serverRow(s: AcpMcpServerSetting)}
  <div class="name-line">
    <code>{s.name}</code>
    <span class="sk-badge">{transports.find((t) => t.value === s.type)?.label}</span>
  </div>
  <div class="sk-muted mono">{s.type === 'stdio' ? [s.command, ...(s.args ?? [])].join(' ') : s.url}</div>
  {#if (s.secrets?.length ?? 0) > 0 || (s.headers?.length ?? 0) > 0}
    <div class="sk-hint">Secrets: {[...(s.secrets ?? []), ...(s.headers ?? []).map((h) => h.secret)].join(', ')}</div>
  {/if}
{/snippet}

{#snippet serverEditor({ draft: d, errors }: { draft: Draft; errors: Record<string, string>; mode: 'create' | 'edit'; item: AcpMcpServerSetting | null })}
  <div class="editor-grid">
    <Field label="Name" error={errors.name} hint="How the agent knows the server.">
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input mono" bind:value={d.name} autocomplete="off" spellcheck="false"
          placeholder="github" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
    <Field label="Kind" group>
      {#snippet children({ describedBy })}
        <Segmented options={transports} value={d.type} {describedBy} onChange={(v) => (d.type = v)} />
      {/snippet}
    </Field>
  </div>
  {#if d.type === 'stdio'}
    <Field label="Command" error={errors.command} hint="The program, on the host the agent runs on.">
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input mono" bind:value={d.command} autocomplete="off" spellcheck="false"
          placeholder="npx" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
    <Field label="Arguments" optional hint="One per line.">
      {#snippet children({ id, describedBy })}
        <textarea {id} class="sk-input mono" rows="3" bind:value={d.argsText} spellcheck="false" aria-describedby={describedBy}></textarea>
      {/snippet}
    </Field>
    <Field label="Secrets" optional error={errors.secrets}
      hint="Names from Settings → Secrets, set as environment variables. Never type a key here.">
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input mono" bind:value={d.secretsText} autocomplete="off" spellcheck="false"
          placeholder="GITHUB_TOKEN" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
  {:else}
    <Field label="URL" error={errors.url}>
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input mono" bind:value={d.url} autocomplete="off" spellcheck="false"
          placeholder="https://mcp.example.com/mcp" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
    <div class="editor-grid">
      <Field label="Header" optional error={errors.header}>
        {#snippet children({ id, describedBy, invalid })}
          <input {id} class="sk-input mono" bind:value={d.headerName} autocomplete="off" spellcheck="false" aria-describedby={describedBy} aria-invalid={invalid} />
        {/snippet}
      </Field>
      <Field label="Prefix" optional>
        {#snippet children({ id, describedBy })}
          <input {id} class="sk-input mono" bind:value={d.headerPrefix} autocomplete="off" spellcheck="false" aria-describedby={describedBy} />
        {/snippet}
      </Field>
      <Field label="Secret" optional hint="Its value follows the prefix.">
        {#snippet children({ id, describedBy })}
          <input {id} class="sk-input mono" bind:value={d.headerSecret} autocomplete="off" spellcheck="false"
            placeholder="MCP_TOKEN" aria-describedby={describedBy} />
        {/snippet}
      </Field>
    </div>
  {/if}
{/snippet}

<SettingGroup title="Your MCP servers"
  description="Given to every /acp agent besides BeagleTerm's own. A server whose secret the agent's host does not hold, or an HTTP server for an agent that cannot use one, is left out and the chat says so.">
  <CollectionEditor
    items={servers}
    getKey={(s) => s.name}
    noun="server"
    itemLabel={(s) => s.name}
    searchText={(s) => `${s.name} ${s.command ?? ''} ${s.url ?? ''}`}
    empty={emptyState}
    {createDraft}
    {editDraft}
    {validate}
    {save}
    {remove}
    removeWarning={() => 'Agent chats started after this no longer get it.'}
    row={serverRow}
    editor={serverEditor}
  />
</SettingGroup>

<style>
  .name-line { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .mono { font-family: var(--font-mono, monospace); font-size: 0.92em; }
  .editor-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(12rem, 1fr)); gap: 0 18px; }
</style>
