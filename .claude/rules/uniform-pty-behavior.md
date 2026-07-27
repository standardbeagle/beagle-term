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
