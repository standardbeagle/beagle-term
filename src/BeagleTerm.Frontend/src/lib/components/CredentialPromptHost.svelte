<script lang="ts">
  /**
   * Shows the credential question the backend is waiting on longest (authPromptStore's head).
   *
   * Keyed on the request: each question gets its own AuthDialog and so its own empty field and its
   * own request id. Unkeyed, one dialog instance was reused as the queue advanced, and the password
   * typed for one host sat pre-filled in the next host's prompt, one click from being sent there.
   */
  import AuthDialog from './AuthDialog.svelte';
  import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
</script>

{#if authPromptStore.credential}
  {#key authPromptStore.credential.requestId}
    <AuthDialog
      prompt={authPromptStore.credential.prompt}
      requestId={authPromptStore.credential.requestId}
      host={authPromptStore.credential.hostLabel ?? authPromptStore.credential.connectionKey ?? null}
      offerRemember={authPromptStore.credential.offerRemember === true}
      onSubmit={(rid, credential, remember) => authPromptStore.respond(rid, credential, remember)}
      onCancel={(rid) => authPromptStore.cancel(rid)}
      onTimeout={(rid) => authPromptStore.timedOut(rid)}
    />
  {/key}
{/if}
