---
paths:
  - "src/BeagleTerm.Frontend/**/*.svelte"
  - "src/BeagleTerm.Frontend/**/*.ts"
---

# PTY 行為齊一 — 不論連類

凡 PTY 會話 — 本地、WSL、SSH workspace — 行止皆同。用者見一。不應因主異。

## 律

- PTY 始為 inline。高 300px 為度。勿自全屏。
- 欲展者。點執行首之全屏鈕。
- `createInlinePtyExecution()` 勿受 `autoFullscreen` 參。
- 勿於 PTY 渲染按連類分支。若 PTY 組件見 `if (isRemote)`。抽象誤矣。
- 終端縮放、輸入、輸出、生滅 — 諸連類同路。
- 例外一：**代理詳視**（agent detail）。窗格之最新活 PTY 若為代理（daemon 之 activity `agent`：claude、agy、codex…），
  則其塊默認伸滿窗格之餘（`ExecutionBlock stretched`），其上為通知之輪播（`AgentCarousel`）。
  其塊居文流之中，高恰一窗格。勿以 absolute 覆之，勿禁其滾：前後之輸出必可滾至（「Earlier output」鈕、滾輪、鍵盤、觸屏）。
  滾動不得改 PTY 之寸。
  此依程式而定。非依連類。本地、WSL、SSH 皆同。用者可點「Inline」復常寸，其擇存於桌之 daemon（`agent-detail.svelte.ts`）。
- 窗格隨末之律唯一：`stick-to-bottom.ts`（AI 談與終端共之）。於窗格行新命令，則該窗格復隨其末；用者上滾，則輸出不得奪之。
