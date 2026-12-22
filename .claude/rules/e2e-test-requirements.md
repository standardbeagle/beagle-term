---
paths:
  - "tests/playwright/**/*.ts"
---

# E2E 試之要

## 強制 E2E 之律 (MANDATORY)

**凡涉下列之修，必附 E2E 試。非 unit test 可代。**

| 修域 | 必要 E2E 治具 |
|------|--------------|
| WSL 連接 / bootstrap / deploy | WSL (`checkWslFixture`) — 可跳然需可見跳 |
| SSH 連接 / session server deploy | `beagle-test-ssh` Docker (port 2232) — 可跳然需可見跳 |
| session bridge / sm.connect / sm.* | 上兩者之一 |
| 會話重連 / stale binary / upgrade | WSL + SSH Docker 兩者 |
| 認證 / credential prompt | `beagle-test-ssh-passphrase` (port 2228) |
| PTY 行為 | Docker PTY 治具 |
| SC 部署路（linux-x64，無 dotnet） | `beagleterm-ssh-nodotnet` Docker (port 2229) — 可跳然需可見跳 |
| FD 部署路（linux-x64-fd，需 dotnet） | `beagle-test-ssh` Docker (port 2232) — 可跳然需可見跳 |

**「DLL 鎖」非跳 E2E 之由。** dev server 已跑。E2E 試連現跑後端，不需重建。

**「WSL/SSH 不可得」非跳 E2E 之由。** 用 `Skip.If` / `test.skip` 明跳。試存。治具缺時跳。

## 可見跳之律

```typescript
// GOOD — 明跳，CI 可見
test.skip(!isWindows || !await checkWslFixture(), 'WSL fixture unavailable');

// BAD — 無試，無覆蓋
// (不寫試)
```

## SessionServer 之二進制

LocalSessionBridge 索 `BeagleTerm.SessionServer.dll` 於後端出處。試前必建：

```bash
dotnet build src/BeagleTerm.SessionServer -o src/BeagleTerm/bin/Debug/net10.0/
```

無此檔。後端啟。然 `createSession` 皆敗。報「Local bridge is not available」。

## 大跑之間重啟

連試七十餘。PowerShell runspace 枯。健檢點仍返 200。雖會話不可生。故整跑之間重啟後端。

## Claude 之仿

指 `BEAGLE_CLAUDE_PATH` 於仿：

```bash
BEAGLE_CLAUDE_PATH="node tests/playwright/fixtures/mock-claude.js" dotnet run ...
```

## ACP 之仿

指 `BEAGLE_ACP_COMMAND` 於仿 ACP 代理（`mock-acp.js` 說真 ACP JSON-RPC）：

```bash
BEAGLE_ACP_COMMAND="node tests/BeagleTerm.Tests/Fixtures/mock-acp.js" dotnet run ...
```

`acp.spec.ts` 依 `BEAGLE_ACP_COMMAND` 之有無明跳（`test.skip`）。同仿亦供 C# `AcpServiceLifecycleTests`（經 `command` 參注入），故單一仿覆單元與 E2E 二層。無 node 則 `SkippableFact` 明跳。

## 具名代理之替（agent shims）

`/acp copilot` 以名啟 `copilot --acp --stdio`。不經 `BEAGLE_ACP_COMMAND`（彼唯管裸 `/acp`）。
故試之須 PATH 上有假 `copilot`：`tests/playwright/fixtures/agent-shims/`（`copilot` sh 與 `copilot.cmd`）
棄其旗。以 `node mock-acp.js` 應之。後端之 PATH 前置此目錄。並設 `BEAGLE_E2E_AGENT_SHIMS=<目錄>`
（`scripts/start-backend.ps1`；CI 自啟之後端由 `playwright.config.ts` 設之）。
`acp-builtin-agents.spec.ts` 依其有無明跳。勿置此目錄於用者之 PATH。

### 真代理之禁（AgentStandIns）

試不啟真代理。真者以機主之名登入：耗其額、改其設、代其答問。昔一 spec 列 `agy` 於 backlog，三者皆犯。
蓋伺取登入殼之 PATH，真者反居替身之前。故律依檔所在，不依 PATH 之序。

- 所禁之名：`claude`、`agy`、`codex`、`codex-acp`、`opencode`、`copilot`、`gemini`。
- 唯此諸目錄之檔可用其名：`fixtures/agent-shims/`，及 spec 自書假者之暫目錄（`e2eTmpdir()`）。餘者伺不見、不啟。
- 拒則書於 `.agent-refusals/<instance>.log`。`fixtures/agent-refusals-reporter.ts` 讀之，令其試敗並言其故。
- 殼中手打裸名者，遇 `fixtures/agent-guard/` 之樁而止。
- 新增之代理：先置替身於 `agent-shims/`。並增其名於 `AgentStandIns.Guarded` 與 `agent-guard/`。
- **欲試真者，必指其名**：`BEAGLE_E2E_REAL_AGENTS=opencode tman e2e1 tests/acp-agents.spec.ts`。後端須以同變數而啟。
- 有意試其拒者：先 `test.info().annotations.push({ type: EXPECTED_REFUSAL, description: '<名>' })`。
- 未及者：殼中手打絕對路徑；經 `npx`／`node …/cli.js` 而啟者；WSL／SSH 之伺。WSL 之 spec 唯於專用 distro（內為替身）或指名乃行。
- 默實例恆不受此律。

Copilot SDK（`/pilot`）已刪。無其仿。

## 治具之命：一跑一屬，跑終即除

Docker 治具不常駐。不跨跑復用。每容器跑一 SessionServer 守護。昔常駐者積九。存十三分至二時。幾竭記憶。

- **跑建之。** 每容器標 `tman.run=<TMAN_RUN_ID>`（兩 `docker-compose.yml` 諸服皆有）。
- **跑終自除。** 全跑：`scripts/run-e2e.ps1` 之 `finally`。`e2e1` 及直跑 playwright：`global-setup.ts` 所返之 teardown。`tman integration`／`tman fixtures`：`scripts/with-fixtures.ps1` 之 `finally`。
- **跑死則 tman 收。** 標之跑不復活，tman `docker rm -f -v`。此為後盾，非常道。
- **TMAN_RUN_ID 必入 WSL。** Docker 居 WSL。Windows 之變數唯 `WSLENV` 列之乃過。呼 `wsl` 者皆須帶之（`Enable-TmanRunIdInWsl`、`global-setup.ts` 之 `fixtureEnv`、`lifecycle.sh`）。無之則標空。無人收。
- **一時唯一跑可持。** 名與埠皆定。`setup.sh` 唯復用己跑所屬且皆運行者。他跑尚活則候（`BEAGLE_FIXTURE_WAIT_MIN`，默三十分），逾則敗。餘者（死跑之、無標、半停）皆除而重建。
- **必經 tman 跑。** `tman e2e`、`tman e2e1 <spec>`、`tman integration`（`Category=SshIntegration`）、`tman fixtures`（持之以手試，`tman kill fixtures` 終之）。勿裸跑 `setup.sh`／`docker compose up` 而棄之。
- 新治具容器：加 `tman.run` 標、入其 teardown 之名單、setup 呼 `claim_fixtures`。詳見 `docker-fixtures` 技。

`global-setup.ts` 為其 playwright 進程建治具（`BEAGLE_SKIP_FIXTURE_SETUP` 則否）。敗不阻 — 試則優雅跳。

## Docker SSH 治具拓撲

| 埠 | 容器 | .NET | 二進制路 |
|----|------|------|----------|
| 2232 | beagleterm-ssh-fixture | 有 | linux-x64-fd（FD）— 埠 2232 非 2222：避主機 portproxy 佔 2222 |
| 2223 | beagleterm-ssh-password | 有 | linux-x64-fd（FD） |
| 2224 | beagleterm-ssh-multiauth | 有 | linux-x64-fd（FD） |
| 2225 | beagleterm-ssh-noserver | 有 | 無（測無服端） |
| 2226 | beagleterm-ssh-ed25519 | 有 | linux-x64-fd（FD） |
| 2227 | beagleterm-ssh-ecdsa | 有 | linux-x64-fd（FD） |
| 2228 | beagleterm-ssh-passphrase | 有 | linux-x64-fd（FD） |
| 2229 | beagleterm-ssh-nodotnet | 無 | linux-x64（SC） |

SSH config host aliases（`~/.ssh/config` 中）：`beagle-test-ssh`（2232）、`beagle-test-ssh-password`（2223）、`beagle-test-ssh-multiauth`（2224）、`beagle-test-ssh-noserver`（2225）、`beagle-test-ssh-ed25519`（2226）、`beagle-test-ssh-ecdsa`（2227）、`beagle-test-ssh-passphrase`（2228）、`beagle-test-ssh-nodotnet`（2229）。

FD 路需遠端有 .NET 10+。SC 路自足，無需 dotnet。連時後端探針自擇路（`IsDotNetCompatible`）。

## 選擇器陷阱

- 背景板已併入 dock。右欄用 `aside.dock-sidebar`。恆在 DOM。空或收則以 CSS 隱。`.sidebar` 唯桌之 `nav.sidebar`。
- 錄中之塊用 `.desktop-content:not(.hidden) .exec-slot:not(.parked) .execution-block`。dock 之終端、背景籤之活終端。其塊不卸。藏於 `.exec-slot.parked`（display:none）以存其屏。工作頁跨 spec 共用。故 `.last()` 或得他 spec 所遺之藏塊。數亦多一。
- `.xterm` 勿點其中。行中之塊唯示有出之行。`.xterm` 仍全高。其中被裁。點落 `.output-container`。點左上（`{ position: { x: 20, y: 6 } }`）。如 `focusXterm`。
- `.execution-block` 乃真。非 `.execution`。Svelte 混組件樣式。然類名存於 DOM。
- `.tab-new` 鈕居 DesktopSidebar。非 TabBar。
