# BeagleTerm production user journeys

Date: 2026-10-18  
Status: acceptance catalog proposed by the production review; implementation is not declared complete.  
The production review that proposed this catalog (2026-10-18) is historical and was removed; `git log --diff-filter=D -- docs/production-readiness-review-2026-10-18.md` recovers it.

The product promise is a persistent workspace for local and remote work: the user knows where an action will happen, leaves work running, returns to the same work, and can act on the items that need attention. Shells, files, widgets, ports, and agents must form one coherent journey.

The existing 22 story areas remain part of this catalog. The additions below cover their missing entry, failure, recovery, and end-of-life paths. A scope decision is required for competitive additions; it is not an assertion that the implementation already supports them.

## Actors and release scope

| Actor | Primary outcome |
| --- | --- |
| New user | Install, understand the workspace, and complete a first task without developer tooling |
| Local developer | Use shell/TUI/structured output while retaining cwd, environment, and work |
| Remote developer | Use WSL or SSH with predictable host identity, authentication, files, tools, and recovery |
| Developer with multiple hosts | Switch and monitor work without one unavailable machine blocking another |
| Agent operator | Start concurrent agents, control permissions, answer questions, review results, and return later |
| Automation author | Address the intended host/session reliably and inspect or control work without depending on a selected GUI tab |
| User maintaining an installation | Upgrade, back up, migrate, diagnose, and remove the application without losing unrelated work |

Use Windows plus local/WSL/SSH Linux x64 as the primary validation track reflected in the current harness. Every additional client OS, remote OS/architecture, shell, authentication method, and transport advertised for a release needs its own supported/limited/unsupported entry. Docker raw PTY is distinct from a session-server workspace.

## Definition of an accepted journey

For every journey record the entry point, prerequisites, visible progress, successful outcome, recoverable failure, cancellation, reconnect/restart behavior, and explicit destructive end. Attach test evidence for the current release revision.

Apply these invariants throughout:

- Display the acting host and resource identity before accepting input. Unknown or stale identity must not fall back to a different host or cwd.
- Keep a draft and its original file identity through view changes, disconnect, and restore.
- Closing a tab or client detaches. Shutdown, kill, forget, overwrite, and replacing a live daemon are distinct user decisions.
- A retry must not blindly repeat a command or write whose remote outcome is unknown.
- Every request ends visibly as success, failure, cancelled, still progressing, or outcome unknown. A console-only error is insufficient for a user workflow.
- Preserve usable work when one host fails. A local daemon failure must not silently reroute a remote operation.
- Permission state is separate from conversational input. Looking at or replaying a prompt is not approving it.
- Retained output and recovered transcripts must disclose truncation, retention expiry, and process loss honestly.
- Keyboard, focus, accessible names, screen-reader status, IME, and high-DPI behavior are part of the same journey.

## Existing story coverage map

This keeps the areas and identifiers of an earlier catalog of 66 session stories. That catalog described code that is gone and was removed; `git log --diff-filter=D -- docs/stories/session-user-stories.md` finds the commit. “Anchors” identify useful existing coverage; acceptance also requires the cross-cutting stories below.

| Existing area | Existing IDs | Anchors and production completion work |
| --- | --- | --- |
| Local PowerShell | US-1.1–1.4 | `execute`, `session-lifecycle`, `cancel`, `completion` specs; verify idle detached state retention (B02) |
| Local PTY | US-2.1–2.4 | `pty`, `pty-contract-all-channels`, `inline-pty-and-detach-survival`; cover fast exit, signals, replay, truncation |
| SSH workspace | US-3.1–3.3 | `connection-ui-flow`, `connections`, `ssh-configs`, `ssh-pty`; retain complete saved auth/config identity (B05) |
| WSL workspace | US-4.1–4.2 | `wsl-bootstrap`, `wsl-pty`, `wsl-reconnect-cancel`; cold deploy, distro unavailable, independent instance ownership |
| AI chats | US-5.1–5.4 | `acp`, `acp-multi-chat`, `acp-reconnect`, remote slash-command specs; `acp-builtin-agents` (`/acp copilot`); reconcile Claude's actual process path (B01) |
| Desktop layout | US-6.1–6.4 | `desktops`, `desktop-lifecycle`, `desktop-persistence`, `dock`; detach versus shutdown and independent clients |
| Profiles and history | US-7.1–7.2 | `session-profiles`; test connection behavior, refusal, and persistence, beyond create/update UI (B05/B06/B08) |
| Background execution | US-8.1 | `background`; completion, notification, retained output, owner identity, reconnect |
| File viewing/editing | US-9.1 | `viewer`, `review-regressions`; stable file identity, conflicts, encoding, drafts (B03/B04/B09) |
| Transfers | US-10.1 | `drop-upload`, `review-regressions`; binary integrity, bounds, links, conflicts, cancel, unknown outcome, retry |
| Environment and shell | US-11.1 | `desktop-cwd-isolation`, shell tests; host truth, no stale local fallback |
| Watches and notifications | US-12.1 | Process-watch tests and attention stores; detached/background completion and OS signals |
| Plugins | US-13.1 | Plugin handler/asset tests; packaged dynamic loading, trust, failed plugin, disable/remove |
| Session isolation/authentication | US-14.1–14.2 | `desktop-isolation`, `multi-desktop`, SSH auth matrix; host keys, credential cancellation, takeover |
| cwd, environment, profiles, PATH, signals, history | US-15.1, US-15.1a, US-15.2–15.10 | `desktop-cwd-isolation`, `bash-transpile`, `shell-tui-contract`, `keyboard`, `history`; safety across restore and long absence |
| Remote shell defaults | US-16.1–16.3 | `ssh-pty`, `wsl-pty`, agent resolver tests; login PATH, shell profiles, unsupported shell/platform |
| Sleep, networking, reconnect | US-17.1–17.6 | `connection-timeout`, `connect-restore-robustness`, reconnect specs; physical sleep/VPN changes and ambiguous command delivery remain separate acceptance |
| Tab state/visibility | US-18.1–18.3 | `pty-desktop-switch`, `persistence-reload`, dock tests; hidden resource use and attention |
| Background lifecycle | US-19.1–19.4 | `background`, jobs and daemon survival tests; completed-while-away versus lost/exited/retained output |
| Overview and process controls | US-20.1–20.2 | Sidebar/dock/process tests; correct activity, per-host identity, graceful stop then force kill |
| Process state machine | US-21.1–21.2 | Process-state/store tests, `shared-sm-kill-survival`; all entry/exit/race paths, not only isolated transitions |
| Terminal sizing | US-22.1–22.4 | `pty-resize`, `pty-xterm-edge-cases`; alternate screen, hidden pane resize, Unicode/IME, DPI and multiple client sizes |

## Additional core journeys

### US-23.1 Install and reach a useful first workspace

As a new user, I can obtain a supported package, learn its prerequisites, launch it, and run a local command before connecting another machine.

Acceptance:

- The documented installer, executable names, runtime requirements, version check, update path, and uninstall path match the shipped artifacts.
- Test a clean supported machine without a .NET SDK, Node, developer checkout, or pre-existing session daemon. If a runtime or WebView is required, provide an actionable installation path.
- A native packaged window loads all lazy chunks and creates a local session. The first error has an actionable repair/retry path.
- Explain desktop, process, background, detach, shutdown, rich shell, and raw terminal through working actions and concise help.
- A first SSH/WSL workspace and an agent can be reached through discoverable UI, with required host-side tools and accounts made clear.

### US-23.2 Configure and repair a saved connection

As a remote user, I can import or enter a destination once, test it, correct errors, and reconnect using the same policy later.

Acceptance:

- Preserve alias, resolved host, user, explicit/default port, key paths, auth policy, and supported SSH config semantics through save, connect, reload, and restore.
- Pending operations display pending; only acknowledgment displays Saved. A refusal preserves form input and explains how to correct it.
- Test means reachability/authentication if labeled that way; field validation is labeled validation.
- Cancel pending connect/auth, edit a failed destination, retry it, and remove a profile while offline without killing its remote work.
- Every offered transport has an actual working connection path and accurate capabilities. Docker profiles must satisfy B06 before being advertised.

### US-23.3 Recover authentication and host trust

As a remote user, I can distinguish an unavailable host from a missing key, expired credential, rejected password, changed host key, or unsupported SSH directive.

Acceptance:

- Exercise agent, custom key, encrypted key/passphrase, password, cancellation, expired auth, and the advertised multi-factor methods.
- Never weaken changed-host-key refusal to make reconnect pass. Show a supported verification/repair path.
- Test advertised bastion/jump-host, `Include`, `Match`, nondefault port, and agent-forwarding behavior; state unsupported combinations explicitly.
- Permission/auth dialogs identify their host, queue multiple hosts correctly, and cannot submit answers after expiry or to another request.
- Credential values and key material do not enter profile exports or ordinary diagnostic logs.

### US-23.4 Customize the workspace and keep usable settings

As a user, I can choose appearance, fonts, command-input placement, shell defaults, and advertised shortcuts without making the application unusable.

Acceptance:

- Settings persist after acknowledgment and survive relaunch; failure keeps the previous usable value and offers retry.
- System theme continues following the OS until explicitly pinned. Invalid or unavailable fonts, extreme sizes, and corrupt saved preferences recover to readable values.
- Per-client preferences are distinct from host-side shell configuration. A default shell rc file sent to another host is an explicit configuration action with clear scope.
- Reset and export affect the stated settings only. Escape, dialog close, desktop switch, and reconnect preserve focus and unsaved form state appropriately.

### US-24.1 Leave an idle or busy workspace and return later

As a user, I can close the client for lunch or overnight and return to the same surviving shell and work.

Acceptance:

- Test idle variables/functions/environment/cwd as well as active builds, PTYs, jobs, pipes chats, and ACP chats.
- Test beyond every sweep and retention threshold, using controlled time in unit/integration tests and a real long-running soak.
- A completed process retains a truthful exit result and bounded output; a live detached process is not treated as garbage.
- Restore does not start a duplicate process or move input to another runspace. Closing a child does not stop siblings.
- Any explicit retention limit is visible and distinct from unexpected session loss. Resolve B02.

### US-24.2 Resume a discovered session from another client

As a user moving between clients, I can find an existing remote shell and adopt that exact session.

Acceptance:

- Discover the chosen session and preserve its canonical manager identity and shell state through attach, next command, and reload. Resolve B07.
- Identify the current holder. Provide the promised exclusive takeover or read-only observation behavior; never silently steal control.
- A displaced client stops accepting input and is told why. A stale takeover decision does not displace a different holder.
- A temporary discovery failure is not an empty authoritative list and does not delete saved work.

### US-24.3 Distinguish connection loss from daemon and host loss

As a returning user, I can tell which work is alive, which exited, which cannot be verified, and which was lost when its host or daemon stopped.

Acceptance:

- Exercise GUI reload/crash, backend crash, bridge drop, network/VPN change, sleep/wake, WSL shutdown, remote daemon restart, and host reboot.
- A surviving daemon restores the process, screen, and shell state. A new daemon offers recovered history and a clearly fresh/resumed process when appropriate.
- A missing/unknown daemon identity preserves unverified records with retry. Do not infer process death from one failed list request.
- Commands submitted near disconnect are labeled delivered, failed, or outcome unknown. Do not automatically repeat potentially destructive commands.
- Resume a provider conversation only when supported; label a fresh conversation and retained historical transcript accurately.

### US-24.4 Update without surprising the owner of running work

As a user maintaining a workspace, I can understand and choose the effects of installing a new client or replacing a daemon.

Acceptance:

- Show the host, affected running work, compatibility state, and consequences before replacing a serving daemon.
- Keep, cancel, unanswered prompt, replace, replacement failure, deploy-lock contention, and an older compatible server have explicit outcomes.
- Interrupted/corrupt downloads or disk exhaustion must not erase the last usable local installation without a repair or rollback path.
- Verify migration on real previous-version stores, downgrade refusal, interrupted upgrade, and local/remote instance isolation.
- A newer client does not imply running processes magically moved to new code. Recovery is distinct from process survival.

### US-25.1 Edit the intended file safely with concurrent actors

As a user editing alongside agents, I can keep my draft without overwriting the wrong file or another actor's work.

Acceptance:

- Pin the host and absolute file identity on open; retain it through cwd changes, rebind, reload, and recovery. Resolve B03.
- Protect writes with a baseline version. Preserve the draft and offer comparison/merge/reload/save-as/explicit overwrite on conflict. Resolve B04.
- Preserve supported encoding/newlines, or refuse unsupported/binary content before editing. Resolve B09.
- Test rename/deletion, a missing parent, permissions, symlinks under the declared filesystem contract, disconnect mid-save, and a save whose outcome is unknown.
- Reopening another resource must not silently discard a dirty buffer. A draft belongs to a file, not merely a path string shared by different cwd values or hosts.

### US-25.2 Transfer files with truthful progress and recovery

As a remote user, I can upload/download a file or tree, cancel it, and know what reached each filesystem.

Acceptance:

- Identify both endpoints and exact destination. Handle spaces, Unicode, Windows/POSIX paths, binary bytes, empty files/directories, links, and name collisions.
- Document and enforce size limits before allocation. A limit refusal explains an alternative.
- Never traverse destination links outside the selected tree or overwrite a concurrent download silently.
- On cancel or disconnect, distinguish completed, partial, failed, and unknown. Identify or clean partial output safely.
- Retry retains the original source/target/session and does not blindly duplicate or overwrite an operation that may have completed. Resume is an explicit supported capability, not an implied property of Retry.

### US-25.3 Preview untrusted content and use plugins safely

As a user inspecting files and rich output, I can view content without granting it control of the terminal application.

Acceptance:

- Test HTML, SVG, PDF, Markdown, media, iframe messages, and external links in the actual packaged WebView.
- Untrusted preview content cannot reach the native bridge, app state, credential prompts, or arbitrary session-file reads.
- Plugin install/enable/disable/update/remove has a clear trust boundary and failure path. An absent or failing plugin does not prevent shell use.
- Packaged plugin assets and dynamic widget imports work without the Vite dev proxy.

### US-25.4 Explore files and structured output on the intended host

As a user, I can navigate a host's file tree and structured command results, inspect an object, and open the intended resource in another surface.

Acceptance:

- Preserve host/session identity through drill-down, sorting/filtering, copy-path, edit/view actions, and opening another terminal at a directory.
- Handle hidden files, permission denial, missing/renamed directories, links, large directories, refresh/watch invalidation, and disconnected roots without showing local data as remote.
- A rich object command retains useful structure through supported pipelines; text-oriented pipelines and raw terminal programs retain their expected semantics.
- Keyboard traversal, virtualization/pagination, cancellation of obsolete listings, bounded output, and frozen/restored panel state work across local/WSL/SSH.

### US-25.5 Inspect and change a Git repository safely

As a developer, I can understand the repository's state, review a diff, stage the intended changes, and resolve an interrupted Git operation in that repository.

Acceptance:

- Bind status, diff, log, branch, worktree, stash, and conflict operations to the intended host and repository, including a panel retained while the foreground shell moves elsewhere.
- Stage/unstage a file or hunk and inspect the resulting index. A concurrent agent edit cannot silently stage a different version than the user reviewed.
- Advertised commit, branch, merge, rebase, stash, and worktree actions expose prerequisites, cancellation, conflicts, and supported recovery/abort paths. Destructive discard/reset/clean require the appropriate deliberate choice.
- Repository locks, untracked/binary/renamed files, submodules, invalid paths, disconnected hosts, and a failed Git process produce a truthful recoverable result.
- Refresh after another actor changes the repository; stale data never authorizes a write in a different repository.

### US-25.6 Inspect a database with accurate capability limits

As a user, I can open a database on the session host, inspect schema and data, run an allowed query, and release its connection.

Acceptance:

- Advertise only implemented providers and operations. Read-only inspection must remain read-only even for user-entered SQL.
- Keep the connection bound to the host and absolute database identity through foreground changes and reconnect. A vanished connection must not retarget to a local/default database.
- Handle locks, missing/corrupt/encrypted/unsupported files, large cells/results, blobs, schema changes, query timeout/cancel, and permission denial with bounded resource use.
- Closing the panel, reload, connection loss, and idle reclamation release server resources while preserving any user draft the product promises to retain.

### US-25.7 Make and inspect API requests safely

As a user working with a service, I can configure an API session, send a request, inspect its response, and repeat or modify the intended request.

Acceptance:

- Resolve relative URLs against the intended service. Scope credentials and default headers to their intended origin on both initial requests and redirects.
- Distinguish caller-supplied headers from session defaults; replacement is not accidental duplication. Unsupported schemes and invalid headers fail visibly.
- Bound request/response sizes and duration, support cancellation, and handle slow/endless bodies, non-JSON responses, binary content, and failed networks without freezing other work.
- History/retry retains method, URL, body, host context, and redacted credential references. Do not automatically repeat a mutation whose outcome is unknown.

### US-25.8 Manage shell state through the same session that executes commands

As a shell user, I can inspect and change environment variables, use history/completion, manage advertised modules and jobs, and see the effect in subsequent commands.

Acceptance:

- Panels and commands read/write the owning daemon runspace; a GUI-side companion runspace is not a substitute.
- Verify environment, module import/removal, job output/stop, history recall/clear, and completion after mutation on local and remote sessions. Environment panel, rich execution, and spawned children must agree while remaining isolated from other managers (B10).
- Busy runspaces, failed module installation/import, permission denial, and cancellation give bounded, actionable outcomes without destroying state.
- History has explicit per-session/cross-session behavior, bounded rendering/retention, and a way to avoid retaining sensitive commands when promised.

### US-26.1 Authorize an agent and answer it while away

As an agent operator, I choose what the agent may do and can return to an unresolved question without losing or replaying the decision.

Acceptance:

- Separate tool permission, conversational question, authentication, working, ready, failed, and disconnected states. Resolve B01.
- A permission request identifies the host, workspace, action, and available scope. Deny and cancel are reliable and visible.
- Detach/reload/reattach preserves outstanding decisions. The notification targets the correct desktop and owner.
- A replayed historical approval does not approve a new request. A declined write or command has no side effect.
- Unrestricted operation requires an explicit setting with clear session/host scope; a background reconnect cannot enable it.

### US-26.2 Set up the agent on the host where work runs

As a user, I can discover a supported agent, resolve missing binaries/accounts, select its provider/model, and verify it runs in the intended workspace.

Acceptance:

- Distinguish local from host-side installation and authentication. Show a host-correct install/login instruction and retry after the prerequisite is satisfied.
- Exercise default command, explicit path, package-manager shim, login PATH, initial prompt, follow-up, abort, graceful close, crash, and provider rate/auth failures.
- Choosing a model or mode reports refusal and preserves the previous working selection.
- Cover Claude and each built-in ACP agent (`copilot`, `agy`, `opencode`, `codex`, `cursor`) on the supported hosts. Protocol mocks verify lifecycle; they do not establish compatibility with every real provider release.

### US-26.3 Review completed work before the next action

As a user delegating changes, I can see what changed, inspect tests and diffs, correct it, and decide whether to stage/commit or continue.

Acceptance:

- Bind the chat, file tree/editor, Git panel, test output, and port preview to the same host/repository or display their differing bindings clearly.
- A background completion points back to its task and workspace, including a failure or partial result.
- Agent edits trigger safe file conflict handling; a stale Git panel refreshes without retargeting.
- Nothing commits, merges, publishes, or reruns a destructive task merely because an agent marked itself done.

### US-27.1 Keep operating when one host is unavailable

As a multi-host user, I can work locally or on another host while a remote is connecting, awaiting auth, disconnected, or recovering.

Acceptance:

- Connection progress, credentials, cancellation, and notifications stay scoped to the correct host/session.
- A host reconnect does not switch the user's current selection or send typed input into an unseen workspace.
- Cached remote information is visibly stale. Unsupported capabilities explain their host-specific status.
- Ports detect, forward, remap conflicts, stop, and reconnect with the user's recorded policy; tunnels bind only to the intended local interface.

### US-27.2 Close, detach, stop, kill, and forget deliberately

As a user finishing work, I can choose between leaving it running and ending it permanently.

Acceptance:

- Explain the difference at the point of action, including last desktop, detached desktops, agent chats, PTYs, jobs, editors, and retained transcripts.
- Graceful stop is distinct from force kill. Refusal or failed shutdown preserves enough identity to retry.
- Offline remove/detach does not falsely claim remote work stopped. Retire/forget explains whether the process remains alive.
- Native window close finishes within a bounded interval even if a dispose path blocks. Test the close callback itself, not only code after the window loop returns.
- Relaunch and recover the work the user chose to leave running; do not resurrect work explicitly forgotten after a confirmed successful deletion.

### US-27.3 Reach a remote service through an owned port forward

As a remote developer, I can discover a listening service, choose whether to expose it locally, and reopen it after a connection interruption.

Acceptance:

- Show service/host/remote port/local address and the active forwarding policy. Remap a conflicting local port and use the remapped address in open/copy actions.
- Ask, always, never, manual start, and manual stop behave consistently across new detections, service restarts, GUI restart, and reconnect.
- Multiple sessions on the same host share the intended forward without duplicate prompts or one pane tearing down another's ownership.
- Stop listening and close active tunnel resources when requested. Keep the listener local to the intended interface; unavailable forwarding never implies the remote service stopped.

### US-28.1 Diagnose a failure without exposing secrets

As a user, I can identify a host/session failure, try an appropriate repair, and provide useful diagnostics.

Acceptance:

- Errors identify the failed action, resource, and safe retry/repair. A health response is not evidence that another runspace can be constructed.
- Diagnostic export reports app/build, instance, host capabilities, connection stage, resource counts, and relevant bounded logs.
- Redact credentials and define how command/chat/file content enters logs and transcripts. Explain retention, clearing, export, and storage location.
- Disk full, transcript drop/truncation, permission errors, and corrupt state are visible and do not silently turn persistence off without an inspectable status.

### US-28.2 Back up, migrate, and remove an installation

As a user, I can move to another machine or uninstall while making an informed choice about my state.

Acceptance:

- Export/import the intended profiles, layout, settings, and drafts without copying credentials inadvertently.
- Use a consistent SQLite backup that accounts for WAL; define migration/version compatibility and corrupted-store recovery.
- Distinguish local client metadata, local daemon work, and remote daemon work. Uninstall does not silently kill or delete remote work.
- State which remote payloads, daemons, transcripts, and locks remain, and provide a scoped cleanup path.

### US-28.3 Use the application accessibly and with real terminal input

As a keyboard or assistive-technology user, I can operate every stage of the workspace without losing focus or input.

Acceptance:

- Traverse create/connect/auth/permissions/editor/file tree/process picker/recovery/settings using the keyboard, with dialog focus containment and restoration.
- Screen readers receive usable status and error messages; color is not the only connection/activity signal.
- Exercise IME composition, non-US layouts, Unicode graphemes/wide characters, clipboard, multiline/bracketed paste, Ctrl+C/Ctrl+D/Ctrl+Z, mouse reporting, resize, and alternate-screen redraw.
- Test high DPI, narrow windows, font changes, reduced motion, and the packaged engines on each supported client platform.

### US-28.4 Keep a workspace healthy for a working week

As a user, I can leave many hosts and processes open without gradual resource exhaustion.

Acceptance:

- Soak local/WSL/SSH managers, PTYs, agents, files, jobs, watches, transfers, and ports while opening/closing/reconnecting clients repeatedly.
- Track managers, detached managers, child processes, handles/fds, memory, transcript storage, queued bytes, CPU while hidden/idle, and input latency.
- Include verbose output, a slow consumer, silent/hung agents, unreachable filesystems, network churn, and a full disk.
- Verify recovery without a test-runner backend restart. Batched E2E is useful isolation and cannot establish the absence of accumulation during one long-lived user session.

## Competitive scope decisions

These complete the product journey definition but are not all mandatory for a narrow first release. Decide and disclose the scope instead of letting a UI imply it.

### US-29.1 Continue an entire remote workspace from another machine

Restore the remote workspace's layout, active processes, chats, repository bindings, and relevant drafts from a second client. Separate portable metadata from client-only secrets/settings. Current GUI-local persistence is not evidence of this capability. If the initial release supports only manual session attach, name that limit and ensure US-24.2 actually preserves the selected session.

### US-29.2 Observe agents launched as ordinary terminal CLIs

Recognize advertised agents running in PTYs and report working, blocked, ready, and unknown with clear confidence. Handle CLI version changes and screen/semantic integration limits. If semantic attention is available only for rich chat integrations, display that distinction rather than treating every idle PTY as an agent waiting for input.

### US-29.3 Isolate and coordinate parallel agent work

Provide an explicit repository/worktree/branch binding per task, prevent accidental concurrent mutation of a shared checkout, and support review plus cleanup when work ends. For a narrower release, clearly identify shared-checkout concurrency and require the user to establish isolation. This is a product-scope decision; the current review does not claim all Git operations are absent.

### US-29.4 Automate remote work while the GUI is absent

Expose the promised server/CLI operations for discovery, prompt/input, waits, cancellation, state, and output with explicit host/session addresses and machine-readable failures. A selected GUI tab must not retarget automation. Decide whether the automation endpoint survives client exit: current GUI-owned control-socket handlers do not establish a headless remote orchestration service.

### US-29.5 Recreate a known workspace without confusing it with recovery

If templates or task launchers are offered, declare the host, cwd/repository/worktree, commands, agents, panes, prerequisites, and restart policy. Distinguish creating new work from attaching existing work. A launcher must not rerun a deployment, migration, or destructive command because a client reloaded.

## Recovery truth table

| Event | What may survive | Required user-visible outcome |
| --- | --- | --- |
| Tab switch or background | Same processes, shell, files, and chats | State remains bound; attention can point back |
| Tab/client detach | Same daemon-owned processes and shell state | Work remains discoverable; no implicit stop |
| Network/VPN loss | Remote daemon and its work | Stale/frozen state, scoped retry, no blind resend |
| GUI/backend crash | Daemon work; durable client metadata to its last acknowledged write | Reattach; classify pending requests honestly |
| Daemon stop/restart/update | Durable records/transcripts; provider session only where supported | Explain process loss, replay history, explicit resume/restart |
| Host/WSL shutdown or reboot | Durable records and provider storage, not arbitrary live processes | Clearly fresh/resumed work; no claimed process survival |
| User shutdown/kill | Only the state explicitly retained by policy | Confirm scope and final result; preserve retry on failure |
| Forget/retention expiry | Nothing promised beyond the stated retention | Explain what is removed and what may still be running |

## Acceptance ledger

For each release, maintain one row per story or independently testable criterion:

`story → supported platforms/hosts → entry point → normal result → cancel/failure → detach/recovery → test and revision → accepted or open`.

Do not mass-check the old draft because a broad suite is green. Close B01–B10 with tests that verify the affected outcome, record skips as unverified, reconcile obsolete API descriptions, and attach native-package evidence separately from browser development-mode E2E.
