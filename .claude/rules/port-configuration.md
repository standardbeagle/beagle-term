---
paths:
  - "src/BeagleTerm.Frontend/vite.config.ts"
  - "tests/playwright/playwright.config.ts"
  - "src/BeagleTerm/Program.cs"
  - "src/BeagleTerm/App/DevServer.cs"
  - "src/BeagleTerm/App/WebSocketTransport.cs"
---

# 埠號。須一致

後端埠、Vite 代理、Playwright baseURL — 三者須同。埠漂則試靜敗。WebSocket 連不成。

## 律

- 後端開發埠由 `--port` 定。默 5280。
- 前端 Vite 居 5273。避 bifrost 常佔之 `5173/5174`。
- `vite.config.ts` 代理 `/ws`、`/session-file`、`/view-file`、`/plugins`。指同埠。
- Playwright `baseURL` 從 `vite.config.ts` 之 `server.port`。
- 改埠則 grep 舊號於諸配置。盡改。
- Playwright 配置可用 `process.env.BASE_URL` 覆蓋。便機動。

## 舊患

埠 5280（昔 5174）或留 Windows HttpListener URL ACL 之宿。程死而存。遇 `EACCES`。換埠。並更諸配。
