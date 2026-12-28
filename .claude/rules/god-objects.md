---
paths:
  - "src/BeagleTerm.SessionServer/SessionServer.cs"
  - "src/BeagleTerm.Services/Code/CodeAnalysisService.cs"
  - "src/BeagleTerm.Core/PowerShell/SmartCompletionProvider.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts"
---

# 神物勿長

檔肥則動頻。動頻則衝突。行為難思。

## 律

- 勿直加 RPC 方法於 `SessionServer.cs`。拆為 handler 或 service。
- 勿直加 handler 於 `MessageRouter.cs`。循 `IMessageHandler` 之式（`AcpMessageHandler`、
  `PtyMessageHandler`、`WorkspaceMessageHandler`）。此檔唯分發，勿使肥。
- 勿直加 store 函於 `desktop.svelte.ts`。先思：當屬更專之 store 否
  （`ai-chat.svelte.ts`、`pty.svelte.ts`、`connection.svelte.ts`）。
- 改 PTY 之 delivery（attach／claim／paint／drain／drop-marker／pipes）者改 `SessionServer/PtyOutputPump.cs`。
  勿於 `ManagedSession`／`ManagedProcess` 復生私律：昔二抄屢漂。契約試：`PtyOutputContractTests`。
- restore／reattach 居 `stores/desktop-restore.ts`。attach／takeover 之判居 `SessionServer/AttachTakeover.cs`。勿還於肥檔。
- `CodeAnalysisService` 可依既有介面拆為 parsing／symbol-extraction／per-language。
- `SmartCompletionProvider` 可拆 per-context strategy（path／cmdlet／parameter／variable）。
- 動此檔時。尋可拆之機。雖小亦減後患。
- 若必動。小而聚。勿同提交改無關之碼。
