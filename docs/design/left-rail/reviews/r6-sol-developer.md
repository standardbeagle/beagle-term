
> plan · gpt-6.1-sol-fast

I’ll check v6 against the earlier review requirements and the current frontend and backend code, focusing on state ownership, implementation gaps, and test risk.
✱ Glob "test-results/sidebar-design/**/*.md" 0 matches
→ Read test-results/sidebar-design
→ Read test-results/sidebar-design/reviews
→ Read .claude/rules
→ Read test-results/sidebar-design/SPEC.md
→ Read test-results/sidebar-design/CHANGES-v6.md
→ Read test-results/sidebar-design/SPEC.md [offset=467, limit=430]
→ Read test-results/sidebar-design/SPEC.md [offset=897, limit=520]
→ Read test-results/sidebar-design/SPEC.md [offset=1340, limit=90]

$ git -C "C:/Users/dev/work/beagle-term" status --short
M AGENTS.md
 M scripts/build.sh
 M scripts/publish-windows.ps1
 M scripts/verify-package.ps1
 M src/BeagleTerm.Capabilities/CapabilityIds.cs
 M src/BeagleTerm.Frontend/package.json
 M src/BeagleTerm.Frontend/pnpm-lock.yaml
 M src/BeagleTerm.Frontend/src/App.svelte
 M src/BeagleTerm.Frontend/src/lib/components/BrowserPanel.svelte
 M src/BeagleTerm.Frontend/src/lib/components/ClaudeChat.svelte
 M src/BeagleTerm.Frontend/src/lib/components/ContextMenu.svelte
 M src/BeagleTerm.Frontend/src/lib/components/DockCard.svelte
 M src/BeagleTerm.Frontend/src/lib/components/DockSidebar.svelte
 M src/BeagleTerm.Frontend/src/lib/components/ExecutionBlock.svelte
 M src/BeagleTerm.Frontend/src/lib/components/InlinePtyTerminal.lazy.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/InlinePtyTerminal.svelte
 M src/BeagleTerm.Frontend/src/lib/components/ObjectTable.svelte
 M src/BeagleTerm.Frontend/src/lib/components/OverlayStack.svelte
 M src/BeagleTerm.Frontend/src/lib/components/ProcessTaskbar.svelte
 M src/BeagleTerm.Frontend/src/lib/components/SettingsOverlay.svelte
 M src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileColumnsView.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileDetails.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileGridView.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileListing.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileLongView.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FilePopoverLayer.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/FileTilesView.svelte
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/file-listing-state.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/file-listing.css
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/file-popovers.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/file-popovers.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/file-listing/file-view-mode.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/TreeViewer.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.mounted.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.svelte
 M src/BeagleTerm.Frontend/src/lib/components/viewers/ViewerOverlay.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/tree-format.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/viewer-routing.test.ts
 M src/BeagleTerm.Frontend/src/lib/components/viewers/viewer-routing.ts
 M src/BeagleTerm.Frontend/src/lib/stores/browser-open.test.ts
 M src/BeagleTerm.Frontend/src/lib/stores/browser-open.ts
 M src/BeagleTerm.Frontend/src/lib/stores/desktop-level-pty-restore.test.ts
 M src/BeagleTerm.Frontend/src/lib/stores/desktop-overlay.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts
 M src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
 M src/BeagleTerm.Frontend/src/lib/stores/inline-pty-lifecycle.test.ts
 M src/BeagleTerm.Frontend/src/lib/stores/interruptions.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/keybindings.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/process-attention.test.ts
 M src/BeagleTerm.Frontend/src/lib/stores/process-attention.ts
 M src/BeagleTerm.Frontend/src/lib/stores/process-state.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/stores/process.svelte.ts
 M src/BeagleTerm.Frontend/src/lib/terminal/gpu-renderer.test.ts
 M src/BeagleTerm.Frontend/src/lib/terminal/gpu-renderer.ts
 M src/BeagleTerm.Frontend/src/lib/terminal/xterm.ts
 M src/BeagleTerm.Frontend/src/lib/utils/attention-message.test.ts
 M src/BeagleTerm.Frontend/src/lib/utils/attention-message.ts
 M src/BeagleTerm.Frontend/src/lib/utils/pty-setup.ts
 M src/BeagleTerm.SessionServer/ActivityClassifier.cs
 M src/BeagleTerm.SessionServer/ActivityPublisher.cs
 M src/BeagleTerm.SessionServer/BeagleTerm.SessionServer.csproj
 M src/BeagleTerm.SessionServer/Capabilities/CapabilityComposition.cs
 M src/BeagleTerm.SessionServer/DesktopRpcHandler.cs
 M src/BeagleTerm.SessionServer/DispatchOrdering.cs
 M src/BeagleTerm.SessionServer/ManagedProcess.cs
 M src/BeagleTerm.SessionServer/ManagedSession.cs
 M src/BeagleTerm.SessionServer/OscSignals.cs
 M src/BeagleTerm.SessionServer/ProcessRpcHandler.cs
 M src/BeagleTerm.SessionServer/Program.cs
 M src/BeagleTerm.SessionServer/PtyEnvironment.cs
 M src/BeagleTerm.SessionServer/PtyOutputPump.cs
 M src/BeagleTerm.SessionServer/SessionManagerInstance.cs
 M src/BeagleTerm.SessionServer/SessionServer.cs
 M src/BeagleTerm/App/Handlers/ProcessHandler.cs
 M src/BeagleTerm/App/Handlers/ViewMessageHandler.cs
 M src/BeagleTerm/App/MessageRouter.cs
 M tests/BeagleTerm.Tests/App/ProcessHandlerInputConnectivityTests.cs
 M tests/BeagleTerm.Tests/App/ViewMessageHandlerTests.cs
 M tests/BeagleTerm.Tests/Capabilities/CapabilityCompositionTests.cs
 M tests/BeagleTerm.Tests/SessionServer/ActivityClassifierTests.cs
 M tests/BeagleTerm.Tests/SessionServer/OscSignalsTests.cs
 M tests/BeagleTerm.Tests/SessionServer/ProcessOpenUrlRpcTests.cs
 M tests/playwright/.gitignore
 M tests/playwright/tests/file-listing-modes.spec.ts
 M tests/playwright/tests/viewer.spec.ts
 M tools/beaglectl/browser.go
 M tools/beaglectl/main.go
 M tools/beaglectl/mcp.go
 M tools/beaglectl/open.go
 M tools/beaglectl/open_test.go
 M tools/beaglectl/skill.go
?? .claude-plugin/
?? docs/features/process-messaging.md
?? src/BeagleTerm.Capabilities/PasteContracts.cs
?? src/BeagleTerm.Frontend/src/lib/components/EndedProcessBar.svelte
?? src/BeagleTerm.Frontend/src/lib/components/ExitedProcessBar.svelte
?? src/BeagleTerm.Frontend/src/lib/components/file-listing/FileThumb.svelte
?? src/BeagleTerm.Frontend/src/lib/components/file-listing/file-thumbnails.test.ts
?? src/BeagleTerm.Frontend/src/lib/components/file-listing/file-thumbnails.ts
?? src/BeagleTerm.Frontend/src/lib/components/file-listing/file-view-mode.test.ts
?? src/BeagleTerm.Frontend/src/lib/components/settings/
?? src/BeagleTerm.Frontend/src/lib/components/viewers/MediaViewer.svelte
?? src/BeagleTerm.Frontend/src/lib/components/viewers/TextViewer.svelte
?? src/BeagleTerm.Frontend/src/lib/preferences/
?? src/BeagleTerm.Frontend/src/lib/stores/browser-preferences.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/stores/browser-preferences.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/image-paste.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/image-paste.ts
?? src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.focus.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/preferences.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/stores/preferences.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/process-clear.ts
?? src/BeagleTerm.Frontend/src/lib/stores/process-messages.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/stores/process-messages.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/pty-reattach.ts
?? src/BeagleTerm.Frontend/src/lib/stores/settings-dialog.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/stores/terminal-preferences.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/stores/tmux-panes.test.ts
?? src/BeagleTerm.Frontend/src/lib/stores/tmux-panes.ts
?? src/BeagleTerm.Frontend/src/lib/terminal/output-flow.test.ts
?? src/BeagleTerm.Frontend/src/lib/terminal/output-flow.ts
?? src/BeagleTerm.Frontend/src/lib/utils/base64.test.ts
?? src/BeagleTerm.Frontend/src/lib/utils/base64.ts
?? src/BeagleTerm.Frontend/src/lib/utils/effect-root.svelte.ts
?? src/BeagleTerm.Frontend/src/lib/utils/focus-return.test.ts
?? src/BeagleTerm.Frontend/src/lib/utils/focus-return.ts
?? src/BeagleTerm.Frontend/src/lib/utils/menu-placement.test.ts
?? src/BeagleTerm.Frontend/src/lib/utils/menu-placement.ts
?? src/BeagleTerm.Frontend/src/lib/utils/terminal-image-paste.test.ts
?? src/BeagleTerm.Frontend/src/lib/utils/terminal-image-paste.ts
?? src/BeagleTerm.Frontend/src/lib/utils/terminal-shift-enter.test.ts
?? src/BeagleTerm.Frontend/src/lib/utils/terminal-shift-enter.ts
?? src/BeagleTerm.SessionServer/AgentPluginEnvironment.cs
?? src/BeagleTerm.SessionServer/Capabilities/PasteRpcHandler.cs
?? src/BeagleTerm.SessionServer/FakeTmuxEnvironment.cs
?? src/BeagleTerm.SessionServer/MessageRpcHandler.cs
?? src/BeagleTerm.SessionServer/PaneRegistry.cs
?? src/BeagleTerm.SessionServer/ProcessMailboxes.cs
?? src/BeagleTerm.SessionServer/ProcessRpcHandler.Panes.cs
?? src/BeagleTerm.SessionServer/WaitChannels.cs
?? src/BeagleTerm/App/Handlers/PasteImageHandler.cs
?? src/BeagleTerm/Capabilities/PasteProxy.cs
?? tests/BeagleTerm.Tests/App/PasteImageHandlerTests.cs
?? tests/BeagleTerm.Tests/Capabilities/PasteRpcHandlerTests.cs
?? tests/BeagleTerm.Tests/SessionServer/AgentPluginEnvironmentTests.cs
?? tests/BeagleTerm.Tests/SessionServer/FakeTmuxEnvironmentTests.cs
?? tests/BeagleTerm.Tests/SessionServer/MessageRpcTests.cs
?? tests/BeagleTerm.Tests/SessionServer/PaneRegistryTests.cs
?? tests/BeagleTerm.Tests/SessionServer/PaneRpcTests.cs
?? tests/BeagleTerm.Tests/SessionServer/ProcessMailboxesTests.cs
?? tests/BeagleTerm.Tests/SessionServer/PtyOutputFlowControlTests.cs
?? tests/BeagleTerm.Tests/SessionServer/WaitChannelsTests.cs
?? tests/playwright/tests/browser-open-target.spec.ts
?? tests/playwright/tests/fake-tmux.spec.ts
?? tests/playwright/tests/perf-pty-throughput.spec.ts
?? tests/playwright/tests/process-messaging.spec.ts
?? tests/playwright/tests/pty-shift-enter.spec.ts
?? tools/beaglectl/agent-plugin/
?? tools/beaglectl/agent_plugin.go
?? tools/beaglectl/agent_plugin_test.go
?? tools/beaglectl/msg.go
?? tools/beaglectl/msg_mcp.go
?? tools/beaglectl/msg_mcp_test.go
?? tools/beaglectl/msg_test.go
?? tools/beaglectl/tmux.go
?? tools/beaglectl/tmux_msg.go
?? tools/beaglectl/tmux_msg_test.go
?? tools/beaglectl/tmux_test.go

→ Read test-results/sidebar-design/CHANGES-v5.md
→ Read test-results/sidebar-design/CHANGES-v4.md
→ Read test-results/sidebar-design/CHANGES-v3.md
→ Read test-results/sidebar-design/research-t3code.md
→ Read test-results/sidebar-design/CHANGES-v2.md
→ Read test-results/sidebar-design/reviews/r5-sol-developer.md
→ Read test-results/sidebar-design/reviews/r5-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-developer.md
→ Read test-results/sidebar-design/reviews/r1-sol-developer.md
→ Read test-results/sidebar-design/reviews/r1-fable-ux.md
→ Read test-results/sidebar-design/reviews/r1-sol-ux.md
→ Read test-results/sidebar-design/reviews/r1-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r1-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-developer.md
→ Read test-results/sidebar-design/reviews/r2-fable-ux.md
→ Read test-results/sidebar-design/reviews/r2-sol-ux.md
→ Read test-results/sidebar-design/reviews/r2-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r2-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r3-fable-developer.md
→ Read test-results/sidebar-design/reviews/r3-sol-developer.md
→ Read test-results/sidebar-design/reviews/r3-fable-ux.md
→ Read test-results/sidebar-design/reviews/r3-sol-ux.md
→ Read test-results/sidebar-design/reviews/r3-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r3-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r4-fable-developer.md
→ Read test-results/sidebar-design/reviews/r4-fable-ux.md
→ Read test-results/sidebar-design/reviews/r4-sol-developer.md
→ Read test-results/sidebar-design/reviews/r4-sol-ux.md
→ Read test-results/sidebar-design/reviews/r4-fable-appearance.md
→ Read test-results/sidebar-design/reviews/r4-sol-appearance.md
→ Read .claude/rules/god-objects.md
→ Read .claude/rules/single-source-of-truth.md
→ Read .claude/rules/no-dom-state.md
→ Read .claude/rules/flush-sync.md
→ Read .claude/rules/test-multi-desktop.md
→ Read .claude/rules/svelte-component-patterns.md
→ Read test-results/sidebar-design/reviews/r5-fable-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-ux.md
→ Read test-results/sidebar-design/reviews/r5-sol-appearance.md
→ Read test-results/sidebar-design/reviews/r5-fable-appearance.md
→ Read src/BeagleTerm.Frontend/src/lib/stores/inline-pty-dock.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/tasks.svelte.ts
→ Read src/BeagleTerm.Frontend/src/lib/components/DesktopSidebar.svelte [limit=550]
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-runtime.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/process-activity.svelte.ts
→ Read src/BeagleTerm.SessionServer/PtyOutputPump.cs [offset=310, limit=360]
→ Read src/BeagleTerm.SessionServer/PtyOutputPump.cs [limit=310]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-shared.ts [limit=135]
→ Read src/BeagleTerm.Frontend/src/lib/stores/preferences.svelte.ts [limit=230]
→ Read src/BeagleTerm.Frontend/src/lib/stores/agent-attachment.ts
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=1520, limit=230]
V6 addresses the background-completion path, chat measurement roots, and missing task-review inventory directly. Two contracts still need closer scrutiny: local generation counters may not identify the same turn across windows, and the output pump now coalesces chunks into frames that can cross the proposed replay cutoff.
→ Read src/BeagleTerm.Services/Git/GitStatusService.cs [offset=150, limit=70]
→ Read src/BeagleTerm.SessionServer/Capabilities/GitRpcHandler.cs [offset=240, limit=140]
→ Read src/BeagleTerm/App/Handlers/UiPreferencesHandler.cs
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=480, limit=95]
→ Read src/BeagleTerm.Frontend/src/lib/stores/overlay-manager.svelte.ts [limit=190]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=1000, limit=250]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=1025, limit=265]
→ Read src/BeagleTerm/App/Handlers/SmReconnectHandler.cs [limit=130]
→ Read tests/playwright/fixtures/index.ts [offset=140, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/components/AiChat.svelte [offset=485, limit=85]
→ Read src/BeagleTerm.Frontend/src/lib/components/Terminal.svelte [offset=1100, limit=65]
→ Read src/BeagleTerm.Frontend/src/lib/stores/attention.svelte.ts [limit=295]
✱ Grep "markBackgrounded|sm:exec:complete|sm:complete" in src/BeagleTerm/App/Handlers · 5 matches
✱ Grep "renderStates|ExecutionRenderState|updateExecutionRenderState" in src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts · 11 matches
→ Read src/BeagleTerm.SessionServer/DetachOutputRing.cs [offset=180, limit=140]
→ Read test-results/sidebar-design/mockup.html [limit=300]
→ Read test-results/sidebar-design/mockup.html [offset=301, limit=270]
→ Read test-results/sidebar-design/mockup.html [offset=571, limit=280]
→ Read src/BeagleTerm/App/Handlers/SmHandler.cs [offset=150, limit=45]
→ Read src/BeagleTerm.Frontend/src/lib/stores/execution-actions.svelte.ts [offset=575, limit=160]
→ Skill "agnt"
→ Read C:/Users/dev/.agents/manuals/agnt/skills/SKILL.md [limit=95]
→ Read test-results/sidebar-design/mockup-lenses-dark.png
→ Read test-results/sidebar-design/mockup-states-dark.png
→ Read test-results/sidebar-design/mockup-app-light.png
→ Read src/BeagleTerm.SessionServer/DetachOutputRing.cs [offset=385, limit=100]
→ Read src/BeagleTerm.Frontend/src/lib/stores/ai-chat.svelte.ts [offset=250, limit=210]
→ Read src/BeagleTerm.Frontend/src/lib/stores/connection.svelte.ts [limit=105]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts [offset=1230, limit=115]
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=550, limit=52]
✱ Grep "new Desktop|retireExitedTile|function createPtyProcess|renderState|function getDesktops" in src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts · 7 matches
✱ Grep "void|Task.Run|SettleAsync|sm.complete" in src/BeagleTerm.SessionServer/SmRpcHandler.cs · 100 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=1180, limit=170]
✱ Grep "bringBackDesktopPty|removeProcess|state === 'exited'|verdict === 'exited'" in src/BeagleTerm.Frontend/src/lib/stores · 12 matches
→ Read src/BeagleTerm.Frontend/src/lib/stores/desktop-restore.ts [offset=2048, limit=62]
SCORE: 8/10

## 1. Verdict

V6 is substantially more implementation-ready: readable-result observation, durable task ownership, atomic ending records, and authoritative task-review inventory genuinely address earlier findings. The proposed component boundaries and most rune-store rules fit this frontend well. I would build the early navigation phases from this design, but several remaining contracts still permit stuck Working rows, incorrect cross-window generations, and restore behavior that contradicts the acceptance tests.

I read the full spec, mockup HTML, changelogs, research, all round-1–5 reviews, the named rules, current sidebar, and supporting source; I also inspected representative supplied renders. No files were modified or tests run.

## 2. MUST-FIX to reach 9/10

1. **Finish backgrounded commands on the actual completion message. — §§2.5, 8, 9.3**

   The distinction between turn completion and presentation `endTime` is correct. However, the proposed fix targets **`sm:exec:complete`**, while ordinary executed commands finish through **`sm:complete`**.

   Source establishes the difference:
   - `execution-actions.svelte.ts:1166–1170` describes `sm:exec:complete` as settlement for commands the backend did **not** run, notably `cls`.
   - `SmHandler.cs:177–184` emits that message for clear commands.
   - Ordinary completion reaches `onSmComplete` at `execution-actions.svelte.ts:1239–1250`, which still holds the event when the execution route is absent.
   - `markBackgrounded` removes precisely that route at line 499.

   **Change:** finish tracked background turns in `onSmComplete` before its route-dependent return, while preserving early-event handling for genuinely unknown executions. Retain the special settlement handler where appropriate, and update the allowed-writers rule accordingly.

   **Acceptance:** run and background a real PowerShell command, receive `sm:complete`, and assert one ending with its actual exit code. The current test wording risks reproducing the spec’s incorrect message assumption.

2. **Complete promotion through creation, exit, and restore—not just the live work key. — §§2.5, 3.8, 9.3**

   Promotion now correctly preserves work identity, but two implementation details remain unresolved:

   - The spec calls `promote(workKey, { executionId: tileExecutionId, … })` **before** retiring the original execution. Today, `inline-pty-dock.ts:96` retires it, and only lines 112–116 create the new tile execution and obtain its ID. Creating that execution also passes through `appendExecution`, the proposed pending-turn writer.
   - The promised **dock → exit → reload → Open worker reaches the tile** conflicts with existing restore behavior. `desktop-restore.ts:2074–2079` explicitly removes a tile when its daemon process is proven exited. The turn index also retains live turns only.

   **Change:** specify an adoption/creation operation that obtains the new presentation identity without registering a second turn, and preserves the original until promotion succeeds. Then explicitly decide how an ended worker remains navigable after reload: retain an ended presentation record/output destination, or change the acceptance contract to an honest ended-worker destination. A daemon process ID alone cannot locate a tile that restore deletes.

   Test promotion failure, one-turn continuity during creation, and the actual exited-tile restore path.

3. **Make generations identify work, and make tombstones enforce deletion. — §§3.7, 11 B8**

   Deterministic thread keys, one-row endings, transactional rekey, and sequence-based listing genuinely close the previous storage holes. Two promises still exceed the defined algorithm:

   - `gen` is a locally incremented counter, but the spec does not establish that different windows assign the **same generation to the same actual turn**. A window that misses a start can label later work with an older number—or reuse a number another window assigned to different work. Ordering `(gen, rev, by)` cannot repair that identity mismatch.
   - The conditional-set rules accept a greater generation or revision even when the stored row is a tombstone. Consequently, the stated “write to `from` afterwards refused” and “late writes cannot resurrect” guarantees do not follow from those rules.

   **Change:** define an authoritative turn identity or an idempotent backend begin-turn operation keyed by actual work identity; restoration must recover that identity without incrementing it. Define tombstones as rejecting ordinary writes, including writes with higher counters, with any legitimate recreation handled explicitly.

   Add tests for missed starts/reattachment between windows, two observations of the same start, and higher-version writes against deleted and rekeyed source rows. Deferring live synchronization remains reasonable; durable turn identity is needed now.

4. **Prevent coalesced output frames from crossing B9’s replay cutoff. — §§3.7, 11 B9**

   Capturing a claim-scoped cutoff and emitting inside the ordered drain is the correct correction to v5. The current pump, however, sends **runs of chunks**, not necessarily one chunk:

   - `PtyOutputPump.cs:609–614` calls `TryPeekRun`.
   - `DetachOutputRing.cs:414–435` coalesces adjacent chunks and returns the **last** sequence in the run.
   - That API has no upper sequence bound.

   A run can therefore contain both the final replay chunk and chunks produced after the claim. Emitting the marker after that frame puts live events inside the frontend’s hydration interval, contradicting the stated boundary.

   **Change:** bound run selection at `replayCutoff` while its marker is owed; send and commit the marker before selecting newer chunks. Define what happens if eviction has already removed the cutoff range, and ensure claim validation covers the marker’s send/commit as well as its payload.

   Extend the continuous-output test to force old and new chunks into the **same backing page**, where coalescing would otherwise cross the cutoff. Preserve the existing pump contract tests across both id-spaces.

5. **Give the shared node graph a lifetime independent of Sessions rows. — §§2.5, 8, 9.1**

   The new ownership paragraph fixes unowned rune factories, but creates another contradiction: per-desktop derivations live inside `DesktopRow`, while Projects, Inbox, pulse, filtering, and collapsed navigation all consume the same node lists. Section 9.1 explicitly allows Sessions to unmount when another lens is selected.

   Disposing `DesktopRow` cannot also dispose the only canonical lists that the other lenses need. Recreating them in each lens would contradict “lens switch → no node built” and introduce multiple projections with separate identity caches.

   **Change:** own the keyed per-desktop derivations in one app/rail-lifetime controller, under an explicitly disposed `$effect.root`, and remove each desktop’s entry when that desktop leaves the controller’s scope. Rows should consume those projections. Keep that controller alive while the rail is collapsed and across lens unmounts.

   **Acceptance:** while Inbox or Projects is selected—and while collapsed—change a background process state and add/remove a chat slot. Assert correct pulse/counts, one affected desktop derivation, stable unchanged node identities, and cleanup after desktop removal.

## 3. Should-fix

- **Finish B10’s paging contract. — §§3.8, 11**  
  The separate inventory and typed failures resolve the previous API overclaim. Specify how enumeration avoids the existing captured-output cap, what a cursor identifies, and how pages behave when the worktree changes between requests. Keep `taskId` on both inventory and patch requests: today `tasks.svelte.ts:245–249` supplies it, and `GitRpcHandler.cs:349–358` enforces the task/worktree binding.

- **Define durable marks for non-thread items. — §§2.4, 3.7, 12**  
  Phase 2b-i settles interruptions **and notices**, but `ThreadKey`/`ThreadRow` do not define host incidents or daemon/older-server notice episodes. Give those items explicit keys and recurrence semantics so settling one outage does not suppress the next.

- **Keep prototype assertions distinct from clipboard proof. — §§3.6, 7.7**  
  The mockup has neither an approval-well `copy` handler nor a working Copy action; its `copy-ok` metric checks reconstructed token text. The changelog acknowledges the limitation. Preserve a real selection-and-clipboard test rather than carrying that metric forward as equivalent evidence.

- **Tighten intermediate-phase acceptance. — §12**  
  T0’s host-binding test should verify routing through the existing task APIs before the new review panel ships. Also state how marks loaded in 2b-ii remain safe when reconciliation is deliberately deferred to 2b-iii.

## 4. What is already strong

- **Observation is genuinely improved:** explicit geometry sampling, separate chat roots, conservative unknown handling, and execution-owned render state address the previous DOM-contract problems.
- **T0 targets a verified existing defect:** tasks currently persist neither owner nor host and restore through a first-session fallback.
- **Rune discipline is concrete:** shallow-map replacement, status/telemetry separation, per-desktop membership, local measurement, and bare `flushSync()` follow the repo’s rules.
- **E2E compatibility is treated seriously:** permanent `isDesktopExecuting` ownership, idle-indicator visibility, active-desktop unread behavior, and centralized Sessions navigation preserve meaningful contracts.
- **Phasing is materially better:** lifecycle refactoring precedes consumers; working-mark producers precede reconciliation; inline approval has its own gate.
- **The host inventory redesign is implementable:** identity stays on work, incidents stay contextual, and recovery shares an act with the existing banner.

## 5. Answers to the open questions

1. **Presence constants:** Keep two minutes and sixty seconds internal and clock-injected; validate long reading/tailing sessions before exposing settings.
2. **Reconnect sequencing:** Prefer the caller’s manager, then serialized stragglers; require both sessions to execute commands and keep shared pending state until recovery completes, including protection against repeated clicks after the immediate acknowledgement.

