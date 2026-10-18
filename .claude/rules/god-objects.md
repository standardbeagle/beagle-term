---
paths:
  - "src/BeagleTerm.SessionServer/SessionServer.cs"
  - "src/BeagleTerm.Services/Code/CodeAnalysisService.cs"
  - "src/BeagleTerm.Core/PowerShell/SmartCompletionProvider.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts"
---

# 神物勿長

檔肥則動頻。動頻則衝突。行為難思。

## 當前之量（覈於 2026-09-02）

| 檔 | 行 |
|---|---|
| `SessionServer.cs` | 1849 |
| `SessionManagerInstance.cs` | 1531 |
| `stores/desktop.svelte.ts` | 1211 |
| `Services/Code/CodeAnalysisService.cs` | 1334 |
| `components/Terminal.svelte` | 1184 |
| `components/ObjectTable.svelte` | 1166 |
| `components/widgets/GitStatusWidget.svelte` | 1140 |
| `Pty/Transport/WorkspaceConnection.cs` | 1139 |
| `components/CommandInput.svelte` | 1133 |
| `Core/PowerShell/SmartCompletionProvider.cs` | 1112 |
| `Pty/Transport/WslConnection.cs` | 1084 |
| `Store/SessionStore.cs` | 1080 |
| `components/AiChat.svelte` | 1046 |

`SessionServer.cs` 與 `SessionManagerInstance.cs` 各持一 PTY id-space（`ManagedSession`、
`ManagedProcess`）。`desktop.svelte.ts` 之 `subscribeLifecycleEvents` 尚可自成一模。

**已解者**：attach／claim／paint／drain／drop-marker／pipes 之 transcript 昔手抄兩份，屢次漂移
（pipes 之 claim 不 hold、forwarding 唯一份有）。今抽為 `SessionServer/PtyOutputPump.cs`，二 id-space
共用之；異處（screen 抑 pipes、forwarding）為其選項，非再抄。契約試：`PtyOutputContractTests`
（三型同試）。改 delivery 者改 pump，勿於 `ManagedSession`／`ManagedProcess` 復生私律。sweep 尚未合。
二類亦各遷己檔（`ManagedSession.cs`、`ManagedProcess.cs`）：2026-10-15 `SessionServer.cs` 2374→1789，
`SessionManagerInstance.cs` 2555→1808。

**已解者**：restore／reattach 管線已拆入 `stores/desktop-restore.ts`（755 行，`createDesktopRestore(deps)`），
`desktop.svelte.ts` 自 1755 減至 1211。attach／takeover 之判已抽為 `SessionServer/AttachTakeover.cs`。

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
