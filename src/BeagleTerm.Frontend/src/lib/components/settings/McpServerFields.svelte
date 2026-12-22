<!-- The fields of an MCP server given to agent chats (docs/features/acp-mcp-servers.md), in Settings → Add-ons' form. -->
<script lang="ts">
  import { mcpTransports, type McpDraft } from '$lib/utils/addon-drafts';
  import Field from './kit/Field.svelte';
  import Segmented from './kit/Segmented.svelte';

  let { draft: d, errors }: { draft: McpDraft; errors: Record<string, string> } = $props();
</script>

  <Field label="Reached by" group>
      {#snippet children({ describedBy })}
        <Segmented options={mcpTransports} value={d.type} {describedBy} onChange={(v) => (d.type = v)} />
      {/snippet}
    </Field>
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

<style>
  .mono { font-family: var(--font-mono, monospace); font-size: 0.92em; }
  .editor-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(12rem, 1fr)); gap: 0 18px; }
</style>
