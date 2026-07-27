---
paths:
  - "src/BeagleTerm/App/MessageRouter.cs"
  - "src/BeagleTerm.SessionServer/SessionServer.cs"
  - "src/BeagleTerm.Frontend/src/lib/stores/desktop.svelte.ts"
---

# 神物勿長

此數檔肥矣。動之最頻。每動則冲突險。行為難思。

## 當前之量（2026-03-30）
- MessageRouter.cs：2510 行。近百提交動十四。
- SessionServer.cs：2173 行。動九。
- desktop.svelte.ts：1624 行。動十一。

## 律

- 勿直加新 handler 於 MessageRouter.cs。拆入 `App/Handlers/`。循 `IMessageHandler` 之式（見 `AiChatMessageHandler`、`PtyMessageHandler`、`WorkspaceMessageHandler`）。
- 勿直加 RPC 方法於 SessionServer.cs。拆為 handler 或 service。
- 勿直加 store 函於 desktop.svelte.ts。先思：當屬更專之 store 否（`ai-chat.svelte.ts`、`pty.svelte.ts`、`connection.svelte.ts`）。
- 動此檔時。尋可拆之機。雖小亦減後患。
- 若必動。小而聚。勿同提交改無關之碼。
