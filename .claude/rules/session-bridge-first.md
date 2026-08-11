---
paths:
  - "src/BeagleTerm/App/**/*.cs"
  - "src/BeagleTerm/PowerShell/**/*.cs"
  - "src/BeagleTerm/Pty/**/*.cs"
  - "src/BeagleTerm.SessionServer/**/*.cs"
---

# 橋先 — 勿直作本地

凡操作 — 讀檔、執命、AI 會話、PTY 之治 — 皆經 session bridge（ISessionBridge / ISessionContext）。雖本地。LocalSessionBridge 使本地與遠同路。

## 律

- 勿於 handler 直呼 `File.*`、`Process.Start`、`PowerShell.Create()`。經 `ISessionContext`。
- 勿驗 `IsRemote` / `IsLocal` 以分支。傳輸自抽象之。
- 新特性涉檔或執程。先立 RPC 於 SessionServer。後經橋召。
- GUI `MessageRouter` 唯分發訊於 handler。handler 用 `ISessionContext`。經橋而透。

## 遷狀（2026-08-11 覈）

- 成：讀寫檔、視檔供、git 操作、傳輸、PTY 會話、AI 會話、**桌布局**（`Services/Layout/LayoutService.cs`
  ＋ `App/Handlers/LayoutHandler.cs`；`DesktopHandler` 已刪）、**執行史**（`SmRpcHandler.sm.getHistory`）。
- 未：無。此遷已竟。

## 何以

此乃 tmux 架構之基。會話伺為本。GUI 薄客也。若於本地越橋。則生歧路。遠程即潰。
