<script lang="ts">
  import { THREAD_MODES, type ThreadMode } from '$lib/stores/chat-queue';
  import { settingsStore, type ClaudeTui, type PsbashrcMode, type SmartCdMode } from '$lib/stores/settings.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import RadioList from './kit/RadioList.svelte';
  import Switch from './kit/Switch.svelte';
  import EnhancedCommands from './EnhancedCommands.svelte';
  import ReviewRules from './ReviewRules.svelte';
  import { ACP_PERMISSION_LEVELS, ACP_PERMISSION_WORDS, type AcpPermissionLevel } from '$lib/stores/acp-permission.svelte';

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

{#snippet smartCdDesc()}
  <code>cd</code> to a name that is not a directory here jumps to the place you meant, as zoxide's <code>z</code> does:
  the directory you visit most, or a project BeagleTerm knows by that name. <code>zi</code> or <code>cd -i</code> lets you
  choose from a list, and Tab offers the best matches first. An existing path always works as before. Applies to a host
  when a session next connects to it.
{/snippet}
{#snippet smartCdHint()}
  Uses the host's own zoxide history when zoxide is installed there; BeagleTerm never installs it. To add it:
  <code>curl -sSfL https://raw.githubusercontent.com/ajeetdsouza/zoxide/main/install.sh | sh</code> (Linux, macOS) or
  <code>winget install ajeetdsouza.zoxide</code> (Windows).
{/snippet}

{#snippet compressDesc()}
  Terminal output from SSH hosts is compressed on its way, so busy terminals hold up your typing less on a slow
  link. In theory the size of compressed data can tell someone who watches the encrypted connection, and can also
  put text on your screen, something about what is shown there. Turn it off if that matters to you. Applies to a
  host when it next connects. A host can turn it off for itself with <code>compress-output "off"</code> in its
  <code>server.kdl</code>.
{/snippet}

<SettingGroup title="Console">
  <SettingRow
    label="Compress output from SSH hosts"
    description={compressDesc}
    modified={!settingsStore.compressOutput}
    onReset={() => settingsStore.setCompressOutput(true)}
    defaultText="On"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.compressOutput} labelledBy={labelId} {describedBy}
        onChange={(on) => settingsStore.setCompressOutput(on)} />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Smart cd (zoxide)"
    description={smartCdDesc}
    stacked
    modified={settingsStore.smartCd !== 'on'}
    onReset={() => settingsStore.setSmartCd('on')}
    defaultText="On"
  >
    {#snippet control({ labelId, describedBy })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.smartCd}
        onChange={(v: SmartCdMode) => settingsStore.setSmartCd(v)}
        options={[
          { value: 'on', label: 'On', hint: "zoxide where it is installed, BeagleTerm's own history elsewhere" },
          { value: 'zoxide', label: 'zoxide only if installed', hint: 'Plain cd on hosts without zoxide' },
          { value: 'off', label: 'Off', hint: 'Plain cd; nothing recorded' },
        ]}
      />
      <div class="sk-hint" data-testid="smart-cd-hint">{@render smartCdHint()}</div>
    {/snippet}
  </SettingRow>
</SettingGroup>

<EnhancedCommands />

{#snippet claudeDesc()}
  Which renderer Claude Code starts on in a terminal. Fullscreen draws on the alternate screen with its own
  scrolling (wheel, PgUp/PgDn), and a reattached terminal shows it exactly. Applies to terminals opened after the
  session next connects (a new desktop or a reload). A <code>CLAUDE_CODE_NO_FLICKER</code>,
  <code>CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN</code> or <code>BEAGLE_CLAUDE_TUI</code> in the environment wins.
{/snippet}

<SettingGroup title="Claude Code">
  <SettingRow
    label="Renderer"
    description={claudeDesc}
    stacked
    modified={settingsStore.claudeTui !== 'fullscreen'}
    onReset={() => settingsStore.setClaudeTui('fullscreen')}
    defaultText="Fullscreen"
  >
    {#snippet control({ labelId, describedBy })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.claudeTui}
        onChange={(v: ClaudeTui) => settingsStore.setClaudeTui(v)}
        options={[
          { value: 'fullscreen', label: 'Fullscreen', hint: 'Flicker-free, mouse support, history inside Claude Code' },
          { value: 'classic', label: 'Classic', hint: "History in the terminal's scrollback" },
          { value: 'off', label: "Claude Code's own setting", hint: 'Set nothing; Claude Code decides (/tui)' },
        ]}
      />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Separate work in /claude"
    description="What a chat does with a message you type while Claude works, when it looks like separate work. A small model checks each one. This is for projects without a choice of their own, which you make in the chat's header; it applies when the session next connects."
    stacked
    modified={settingsStore.claudeThreads !== 'ask'}
    onReset={() => settingsStore.setClaudeThreads('ask')}
    defaultText="Ask me"
  >
    {#snippet control({ labelId, describedBy })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.claudeThreads}
        onChange={(v: ThreadMode) => settingsStore.setClaudeThreads(v)}
        options={[...THREAD_MODES]}
      />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Hint while you type in /claude"
    description="When you pause for a second, a small model checks what you have typed so far. If it looks like separate work, a line above the box says that Alt+Enter runs it in its own thread. This sends text you have not sent yet to your Claude account, and each check uses some of its quota. Projects where separate work is Off are not checked."
    modified={settingsStore.claudeThreadHint}
    onReset={() => settingsStore.setClaudeThreadHint(false)}
    defaultText="Off"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.claudeThreadHint} labelledBy={labelId} {describedBy}
        onChange={(on) => settingsStore.setClaudeThreadHint(on)} />
    {/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Agent chats">
  <SettingRow
    label="Continue after an upgrade"
    description="When an upgrade or restart of the session server cuts off an agent in the middle of a turn, tell it to continue once its conversation is back. Only after the agent has resumed that conversation; a chat that comes back fresh is never told to continue."
    modified={!settingsStore.agentAutoContinue}
    onReset={() => settingsStore.setAgentAutoContinue(true)}
    defaultText="On"
  >
    {#snippet control({ labelId, describedBy })}
      <Switch checked={settingsStore.agentAutoContinue} labelledBy={labelId} {describedBy}
        onChange={(on) => settingsStore.setAgentAutoContinue(on)} />
    {/snippet}
  </SettingRow>
  <SettingRow
    label="Default /acp permissions"
    description="What a new /acp chat may do without asking, until you change it in the chat. A level you choose in a chat is remembered for that agent in that project and wins over this. BeagleTerm reviews allows requests that are clearly safe and asks you about the rest. Allow all approves every request. Every approval is recorded in the chat."
    stacked
    modified={settingsStore.acpPermissionDefault !== 'ask'}
    onReset={() => settingsStore.setAcpPermissionDefault('ask')}
    defaultText="Ask"
  >
    {#snippet control({ labelId, describedBy })}
      <RadioList
        labelledBy={labelId}
        {describedBy}
        value={settingsStore.acpPermissionDefault}
        onChange={(v: AcpPermissionLevel) => settingsStore.setAcpPermissionDefault(v)}
        options={ACP_PERMISSION_LEVELS.map((level) => ({
          value: level, label: ACP_PERMISSION_WORDS[level].label, hint: ACP_PERMISSION_WORDS[level].hint
        }))}
      />
    {/snippet}
  </SettingRow>
  <ReviewRules />
</SettingGroup>

<style>
  .path { display: flex; flex-direction: column; gap: 4px; margin: 6px 0 0 30px; }
  .path-label { font-size: 0.86em; font-weight: 600; }
  .path :global(.sk-input) { max-width: none; }
</style>
