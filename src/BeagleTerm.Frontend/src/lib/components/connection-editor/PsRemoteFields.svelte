<script lang="ts">
  /** What a PowerShell remoting profile asks for. The look of a field is the form's (ConnectionEditor.svelte). */
  import { IDLE_TIMEOUT_CHOICES, type PsRemoteOptions } from '$lib/utils/psremote-options';

  interface Props {
    hostname: string;
    port: number;
    username: string;
    options: PsRemoteOptions;
    onChange: () => void;
  }

  let {
    hostname = $bindable(), port = $bindable(), username = $bindable(), options = $bindable(), onChange
  }: Props = $props();
</script>

<label class="form-label" for="ce-ps-host">Computer</label>
<input
  id="ce-ps-host"
  class="form-input"
  type="text"
  bind:value={hostname}
  oninput={onChange}
  placeholder="server01.corp.example.com"
  required
/>

<label class="form-label" for="ce-ps-transport">Transport</label>
<select id="ce-ps-transport" class="form-input" bind:value={options.transport} onchange={onChange}>
  <option value="auto">Automatic (WinRM on Windows, SSH elsewhere)</option>
  <option value="wsman">WinRM (WS-Management)</option>
  <option value="ssh">SSH (pwsh subsystem)</option>
</select>

<label class="form-label" for="ce-ps-port">Port</label>
<input
  id="ce-ps-port"
  class="form-input"
  type="number"
  min="0"
  max="65535"
  bind:value={port}
  oninput={onChange}
  title="0 uses the default: 5985 (HTTP), 5986 (HTTPS) or 22 (SSH)"
/>

<label class="form-label" for="ce-ps-user">Username</label>
<input
  id="ce-ps-user"
  class="form-input"
  type="text"
  bind:value={username}
  oninput={onChange}
  placeholder={options.transport === 'ssh' ? 'user' : 'blank = you (Kerberos/Negotiate)'}
/>

{#if options.transport !== 'ssh'}
  <label class="form-label" for="ce-ps-ssl">HTTPS</label>
  <label class="form-check">
    <input id="ce-ps-ssl" type="checkbox" bind:checked={options.ssl} onchange={onChange} />
    Use TLS (port 5986)
  </label>

  <label class="form-label" for="ce-ps-config">Endpoint</label>
  <input
    id="ce-ps-config"
    class="form-input"
    type="text"
    bind:value={options.configuration}
    oninput={onChange}
    placeholder="Microsoft.PowerShell (or a JEA endpoint)"
  />

  <label class="form-label" for="ce-ps-auth">Authentication</label>
  <select id="ce-ps-auth" class="form-input" bind:value={options.auth} onchange={onChange}>
    <option value="default">Default (Negotiate)</option>
    <option value="negotiate">Negotiate</option>
    <option value="kerberos">Kerberos</option>
  </select>

  <label class="form-label" for="ce-ps-cred">Credential</label>
  <select id="ce-ps-cred" class="form-input" bind:value={options.credential} onchange={onChange}>
    <option value="default">Current Windows user</option>
    <option value="prompt">Ask when connecting</option>
    <option value="secret">BeagleTerm secret</option>
  </select>

  {#if options.credential === 'secret'}
    <label class="form-label" for="ce-ps-secret">Secret</label>
    <input
      id="ce-ps-secret"
      class="form-input"
      type="text"
      bind:value={options.secretName}
      oninput={onChange}
      placeholder="OPS_PASSWORD (scoped to host:psremote:<computer>)"
    />
  {/if}

  <label class="form-label" for="ce-ps-open">Open timeout (s)</label>
  <input id="ce-ps-open" class="form-input" type="text" inputmode="numeric"
    bind:value={options.openTimeout} oninput={onChange} placeholder="default" />

  <label class="form-label" for="ce-ps-op">Operation timeout (s)</label>
  <input id="ce-ps-op" class="form-input" type="text" inputmode="numeric"
    bind:value={options.operationTimeout} oninput={onChange} placeholder="default" />

  <label class="form-label" for="ce-ps-idle">Keep after a lost connection</label>
  <select id="ce-ps-idle" class="form-input" bind:value={options.idleTimeout} onchange={onChange}
    title="How long the computer keeps the session and what runs in it while you are not connected. Its own maximum wins.">
    {#each IDLE_TIMEOUT_CHOICES as c (c.value)}<option value={c.value}>{c.label}</option>{/each}
    {#if !IDLE_TIMEOUT_CHOICES.some((c) => c.value === options.idleTimeout)}
      <option value={options.idleTimeout}>{options.idleTimeout} seconds</option>
    {/if}
  </select>

  <label class="form-label" for="ce-ps-proxy">Proxy</label>
  <select id="ce-ps-proxy" class="form-input" bind:value={options.proxy} onchange={onChange}>
    <option value="default">Default</option>
    <option value="none">None</option>
    <option value="winhttp">WinHTTP</option>
    <option value="ie">Internet Explorer settings</option>
    <option value="auto">Auto-detect</option>
  </select>

  {#if options.ssl}
    <!-- svelte-ignore a11y_label_has_associated_control -->
    <label class="form-label">Certificate</label>
    <div class="ps-insecure-group">
      <label class="form-check insecure">
        <input type="checkbox" bind:checked={options.skipCa} onchange={onChange} />
        Skip CA check (insecure)
      </label>
      <label class="form-check insecure">
        <input type="checkbox" bind:checked={options.skipCn} onchange={onChange} />
        Skip name check (insecure)
      </label>
      <label class="form-check insecure">
        <input type="checkbox" bind:checked={options.skipRevocation} onchange={onChange} />
        Skip revocation check (insecure)
      </label>
    </div>
  {/if}
{:else}
  <label class="form-label" for="ce-ps-key">Identity File</label>
  <input
    id="ce-ps-key"
    class="form-input"
    type="text"
    bind:value={options.keyFile}
    oninput={onChange}
    placeholder="blank = ssh agent / default keys"
  />
{/if}

<style>
  .form-check.insecure {
    color: var(--intent-error);
  }

  .ps-insecure-group {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
</style>
