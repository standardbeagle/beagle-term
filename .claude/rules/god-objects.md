---
paths:
  - "src/BeagleTerm.SessionServer/SessionServer.cs"
  - "src/BeagleTerm.Services/Code/CodeAnalysisService.cs"
  - "src/BeagleTerm.Core/PowerShell/SmartCompletionProvider.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts"
---

# 神物勿長

檔肥則動頻。動頻則衝突。行為難思。

## 當前之量（覈於 2026-08-11）

| 檔 | 行 |
|---|---|
| `SessionServer.cs` | 1250 |
| `Services/Code/CodeAnalysisService.cs` | 1143 |
| `Core/PowerShell/SmartCompletionProvider.cs` | 1092 |
| `SessionManagerInstance.cs` | 965 |
| `components/ObjectTable.svelte` | 1020 |
| `components/Terminal.svelte` | 1001 |
| `stores/desktop.svelte.ts` | 862 |

**已解者**：`MessageRouter.cs` 昔二五一〇行，今二四二 — 已拆入 `App/Handlers/`。不復為神物。
此表之數易朽。改此律前先量之，勿引舊數。

## 律

- 勿直加 RPC 方法於 `SessionServer.cs`。拆為 handler 或 service。
- 勿直加 handler 於 `MessageRouter.cs`。循 `IMessageHandler` 之式（`AiChatMessageHandler`、
  `PtyMessageHandler`、`WorkspaceMessageHandler`）。此檔既瘦，勿使復肥。
- 勿直加 store 函於 `desktop.svelte.ts`。先思：當屬更專之 store 否
  （`ai-chat.svelte.ts`、`pty.svelte.ts`、`connection.svelte.ts`）。
- `CodeAnalysisService` 可依既有介面拆為 parsing／symbol-extraction／per-language。
- `SmartCompletionProvider` 可拆 per-context strategy（path／cmdlet／parameter／variable）。
- 動此檔時。尋可拆之機。雖小亦減後患。
- 若必動。小而聚。勿同提交改無關之碼。
