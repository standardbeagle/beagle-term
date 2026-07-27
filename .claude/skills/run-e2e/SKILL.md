---
name: run-e2e
description: Run E2E tests with proper setup. Use when you need to start the dev servers and run Playwright tests.
disable-model-invocation: true
---

# 跑 E2E 試

## 速起

```bash
# 1. Start backend (with mock Claude for AI tests)
PSHOME=$(dirname $(which pwsh)) BEAGLE_CLAUDE_PATH="node C:/Users/dev/work/beagle-term/tests/playwright/fixtures/mock-claude.js" nohup dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5174 > /tmp/backend.log 2>&1 &

# 2. Start frontend
cd src/BeagleTerm.Frontend && pnpm dev &

# 3. (Optional) Start SSH fixtures
tests/playwright/fixtures/ssh/setup.sh

# 4. Run tests
cd tests/playwright && pnpm test
```

## 跑選試

```bash
# Single file
cd tests/playwright && npx playwright test tests/my-feature.spec.ts

# Single test by name
cd tests/playwright && npx playwright test -g "my test name"

# With browser visible
cd tests/playwright && pnpm test:headed

# With debug mode
cd tests/playwright && npx playwright test --debug
```

## 要注

- **後端重啟** — 大跑之間。七十餘試則 PS runspace 盡。殺而再啟。
- **健檢點誑** — `http://localhost:5174/health` 仍返 200。雖會話已不可生。末試敗則重啟後端。
- **SessionServer 二進制** — 後端項目自建。缺則 createSession 皆敗。欲跳：`-p:SkipSessionServer=true`。
- **IPv4 明** — 治具用 `127.0.0.1`。非 localhost（Node.js 解為 IPv6 `::1`。HttpListener 不應）。
- **SSH 治具查** — `tests/playwright/fixtures/ssh/check.sh` 驗諸 Docker 是否跑。

## 當前之基

試約 155。治具全啟則過約 112。2-3 之敗乃 cascade 或 timing 之故（獨跑則過）。
