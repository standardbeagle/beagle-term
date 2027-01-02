<script lang="ts">
  /** The dialogs that wait for a decision of the user: a credential, replacing a server, shutting a desktop down, a program's request. */
  import CredentialPromptHost from '$lib/components/CredentialPromptHost.svelte';
  import ConfirmReplaceServerDialog from '$lib/components/ConfirmReplaceServerDialog.svelte';
  import ShutdownDesktopDialog from '$lib/components/ShutdownDesktopDialog.svelte';
  import ReplaceServerChoiceDialog from '$lib/components/ReplaceServerChoiceDialog.svelte';
  import { replaceChoice } from '$lib/stores/replace-choice.svelte';
  import SecretConsentDialog from '$lib/components/SecretConsentDialog.svelte';
  import ConsentDialog from '$lib/components/ConsentDialog.svelte';
  import WebDeviceApprovalDialog from '$lib/components/WebDeviceApprovalDialog.svelte';
  import {
    serverReplacePromptStore, REPLACE_ANSWER_AFTER_WARNING, REPLACE_ANSWER_WHEN_IDLE, REPLACE_ANSWER_YES
  } from '$lib/stores/server-replace-prompt.svelte';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
  import DesktopLayoutDialog from '$lib/components/DesktopLayoutDialog.svelte';
  import { desktopLayouts } from '$lib/stores/desktop-layouts.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { connectionStore, desktopsOnConnection } from '$lib/stores/connection.svelte';

  /**
   * The connect-time replace question was answered: a straight yes is expected to restart what it ends; the two safe
   * replaces attach first and are shown as the replace they started (waiting for idle, or warned and counting down).
   */
  function noteConnectTimeReplace(keys: readonly string[], credential: string) {
    if (credential === REPLACE_ANSWER_YES) interruptions.expectReplacement(keys);
    else if (credential === REPLACE_ANSWER_WHEN_IDLE) for (const k of keys) connectionStore.noteReplaceChosen(k, 'idle');
    else if (credential === REPLACE_ANSWER_AFTER_WARNING) for (const k of keys) connectionStore.noteReplaceChosen(k, 'now');
  }
</script>

<CredentialPromptHost />
<!-- §3.6: put off with Decide later / Esc, it leaves without refusing; never mounted behind
     the password dialog, whose countdown and card keep running meanwhile. -->
{#if serverReplacePromptStore.pending.length > 0 && serverReplacePromptStore.dialogOpen && !authPromptStore.credential}
  <ConfirmReplaceServerDialog
    prompts={serverReplacePromptStore.pending}
    attachedTo={(key) => desktopsOnConnection(desktopStore.desktops, key)}
    onAnswer={(id, credential) => {
      // Approved: what this replace ends restarts on its own, without a toast per part of it.
      const asked = serverReplacePromptStore.pending.find((p) => p.requestId === id);
      if (asked) noteConnectTimeReplace([asked.connectionKey], credential);
      serverReplacePromptStore.answerOne(id, credential);
    }}
    onAnswerAll={(credential) => {
      noteConnectTimeReplace(serverReplacePromptStore.pending.map((p) => p.connectionKey), credential);
      serverReplacePromptStore.answerAll(credential);
    }}
    onExpire={(id) => serverReplacePromptStore.dismissOne(id)}
    onPutOff={() => serverReplacePromptStore.putOff()}
  />
{/if}
<!-- Replace / Replace all on hosts kept on an older server: what each would stop, and when (replace-choice). -->
{#if replaceChoice.hosts}
  <ReplaceServerChoiceDialog
    hosts={replaceChoice.hosts}
    onChoose={(c) => replaceChoice.choose(c)}
    onClose={() => replaceChoice.close()}
  />
{/if}
<!-- What shutting down one desktop, or a group of closed ones, would end (desktop-shutdowns). -->
{#if desktopShutdowns.question}
  {#key desktopShutdowns.question}
    <ShutdownDesktopDialog question={desktopShutdowns.question} onAnswer={(yes) => desktopShutdowns.answer(yes)} />
  {/key}
{/if}
<!-- Saving a desktop as a layout file, or opening one, from its menu. -->
{#if desktopLayouts.asked}
  {#key desktopLayouts.asked}
    <DesktopLayoutDialog {...desktopLayouts.asked} onClose={() => desktopLayouts.close()} />
  {/key}
{/if}
<!-- Secrets reaching a host only through hosts:* (SPEC §6.2). Subscribes its own store. -->
<SecretConsentDialog />
<!-- What only the user may allow a program, wherever the program runs. -->
<ConsentDialog />
<WebDeviceApprovalDialog />
