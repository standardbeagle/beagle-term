<script lang="ts">
  /**
   * A legacy Copilot SDK chat, read-only. BeagleTerm no longer runs the SDK; a desktop that
   * recorded such a chat gets it back as the transcript its host kept (`copilot:transcript`), in
   * the shared AiChat shell, with no composer and nothing behind it. "Start an ACP chat" opens a
   * NEW `/acp copilot` chat beside it (Copilot CLI is an ACP agent). Close forgets the desktop's
   * record only — no RPC, and the transcript stays on the host.
   */
  import { untrack, flushSync } from 'svelte';
  import { send } from '$lib/stores/messages';
  import AiChat from '$lib/components/AiChat.svelte';
  import type { AiChatProviderConfig } from '$lib/components/AiChat.svelte';
  import type { AiChatSession } from '$lib/stores/ai-chat.svelte';
  import {
    requestCopilotTranscript, legacyTranscriptMessages,
    LEGACY_COPILOT_NOTICE, LEGACY_COPILOT_RESTART_LABEL
  } from '$lib/stores/legacy-copilot';

  interface Props {
    session: AiChatSession;
    /** The recorded Copilot session id — the layout record's id and the transcript's key. */
    sessionId?: string;
    sessionManagerId?: string;
    desktopId?: string;
    /** Opens a new `/acp copilot` chat beside this one (the overlay stack supplies it). */
    onStartAcp?: () => void;
    onClose?: () => void;
    onBackground?: () => void;
    onInsertCommand?: (command: string) => void;
  }

  let { session, sessionId, sessionManagerId, desktopId, onStartAcp, onClose, onBackground, onInsertCommand }: Props = $props();

  const providerConfig: AiChatProviderConfig = {
    title: 'Copilot (legacy)',
    agent: 'copilot',
    assistantLabel: 'Copilot',
    emptyStateText: 'Reading the saved Copilot transcript...',
    readOnly: true
  };

  let notice = $state<{ message: string; onRestart?: () => void; restartLabel?: string } | null>({
    message: LEGACY_COPILOT_NOTICE,
    restartLabel: LEGACY_COPILOT_RESTART_LABEL,
    onRestart: untrack(() => onStartAcp)
  });

  function setup(sess: AiChatSession): () => void {
    const id = untrack(() => sessionId);
    const smId = untrack(() => sessionManagerId);
    let disposed = false;
    sess.isConnected = false;
    sess.isProcessing = false;
    if (id) sess.sessionId = id;

    if (id && sess.messages.length === 0) {
      sess.updateStatus('Reading transcript...', sess.lastResponse);
      void requestCopilotTranscript(smId, id).then((outcome) => {
        if (disposed) return;
        if (outcome.ok && outcome.value.found) {
          sess.messages = legacyTranscriptMessages(outcome.value.messages);
          sess.updateStatus('Saved record (read-only)', sess.lastResponse);
        } else {
          sess.updateStatus('Transcript unavailable', sess.lastResponse);
          notice = {
            ...(notice ?? {}),
            message: outcome.ok
              ? 'This Copilot transcript is no longer on its host. Close this chat to discard it.'
              : `This Copilot transcript could not be read (${outcome.error.message}).`
          };
        }
        // Settled from a bus reply: paint now (flush-sync rule — mutate first, then flush).
        flushSync();
      });
    } else {
      sess.updateStatus('Saved record (read-only)', sess.lastResponse);
    }

    return () => {
      disposed = true;
      // Closed by the user (not a desktop switch's unmount): forget the layout record only.
      if (sess.closing && id) send('desktop:forgetAttachment', { id });
    };
  }
</script>

<AiChat
  {session}
  recoveredNotice={notice}
  {desktopId}
  provider={providerConfig}
  onSetup={setup}
  onSendMessage={() => {}}
  {onClose}
  {onBackground}
  {onInsertCommand}
/>
