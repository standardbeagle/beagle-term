---
paths:
  - "src/BeagleTerm.SessionServer/**"
  - "src/BeagleTerm/App/**"
  - "src/BeagleTerm.Services/Layout/**"
---

# Tmux 之架

BeagleTerm 效 tmux。諸會話之態皆居會話伺。不居 GUI。

## 律

- 會話伺為真源。藏：PTY 會話、AI 談、桌布局、執行史、命令史。
- GUI 乃薄客。附離之器。GUI 死。VPN 斷。伺上不失。
- 遠程 `/commands` — 必用遠源。於 WSL workspace 呼 `/claude`。Claude CLI 跑於 WSL 主。非 Windows GUI 機。
- 每連接各有其態。然跨重連而存。
- 管道（session bridge）即態之藏。
- 加新特性時先問：此態須越 GUI 重啟而存否。是則居伺。否則居 GUI。

## 主權非壽 — Ownership is not lifetime

客斷。唯釋其主權。勿殺其會話。

此二者昔為一欄。`_sessionOwners.TryRemove` 之後即 `CloseSession`。故 GUI 一刷。VPN 一斷。
運行中之 agent 即歿。而其旁之 PTY 會話與 PTY 程。皆以設計而存。歧也。

今分之。見 `SessionServer/AgentSessionJournal.cs`：

- `CleanupClient` — 唯 detach。`DetachIf(clientId)` 校 id。防競。
- 離時之通知 — 入有界之 transcript。候重附而重播。
- `*.list` / `*.attach` / `*.detach` — acp、ai 二面皆備。
- `attach` 先發 `acp.created`（繫新 correlationId）。後重播。前端未繫則棄訊。序為要。
- 唯 **已歿** 之 agent 隨時而掃（`PruneExited`）。已離而尚存者。永不掃。掃之即此患。

**戒**：新增 per-connection 之資源時。分主權與壽。問：客斷。此物當釋抑當滅。
agent、PTY、runspace — 皆當釋。watcher、db 連、file watch — 當滅。

## 橋為壽之界 — The bridge is the lifetime boundary

跑於會話伺者。越 GUI 而存。跑於 GUI 內者。與 GUI 俱歿。

故 `ConnectionKey != "local"` 之類分支。非僅犯 `session-bridge-first` 之律。實奪本地會話之壽。
`/acp` 於 WSL 存而於本地歿。同一命令。異其果。今 `AcpMessageHandler.ResolveChannel` 不驗 local。
有 bridge context 即經橋。
`LocalAcpChannel`（GUI 內）唯為無橋之退路。降級之道。非對等之選。

## 遷狀

- 成：PTY 會話居伺。附離之。
- 成：agent 談唯二面。`/acp`（經 `AgentSessionJournal` 附離之）與 `/claude`（pipes 程。其環即錄）。
  皆越斷線而存。`/acp <agent>` 擇其代理：`copilot`、`agy`、`opencode`（默）、`codex`、`cursor`、或任一 ACP 之命。
- 成：本地 `/acp` 經 LocalSessionBridge。與遠同壽。
- 成：桌 → agent 會話之繫（`desktop_attachments.kind`）。重載可復。acp、claude 二面皆復。
- 舊：`kind: 'copilot'` 之繫乃 Copilot SDK（已刪）之遺。不 list 不 attach。唯以 `copilot:transcript`
  （伺 `copilot.transcript`，唯讀）取其錄。得之 → 唯讀而復。示「Start an ACP chat」。開新 `/acp copilot`。
  不得 → 報於 `interruptions`。勿默棄。閉之唯忘其繫。錄永不刪。
- 成：桌 → widget panel 之繫（同表。kind 為 `widget`）。存者乃繫。非其內容。
  panel 之內容乃庫之一瞥。庫必已動。故重載時重取。非復其舊。
- 成：editor／viewer overlay 之繫（同表。kind 為 `editor`／`viewer`）。editor 之未存草稿
  隨 payload 而存。重載復為 buffer。非復為檔。
- 成：執行史之錄與復。daemon console 記 Command／output／Complete（攜 executionId）。
  重載時 `sm:get-history` 重建 transcript。唯填空者。不覆用者已行之新命。
- 阻：無。

## 閉非殺 — Detach is not shutdown

閉一桌之籤。乃離也。非殺也。其程、其繫、其布局皆存。其會話於伺中續行。
故可復。見側欄之「Detached」。

昔則不然。閉即刪其桌。而伺上會話猶行。無一物指之。
用者既不能見。亦不能止。此最劣之境 — 功未止而不可及。

- `desktop:close` → 置 `detached_at`。存其全。
- `desktop:reattach` → 復為籤。攜其舊物。
- `desktop:shutdown` → 先止其功（`closeSession` + `sm:disconnect`）。後令布局忘之。
  序不可倒。先止而後忘。若先忘。則無從知所當止者為何。

`sm:disconnect` 不可省。徒 `closeSession` 者。其 manager 猶持 runspace。功未止也。

**戒**：保「至少一桌」之數。當數**已附**者。非數其列。
離末籤則列中猶有其行。此正離之所以為離。若數其列。則用者得一空窗。
而其諸桌隱於庫中。不可見矣。

## 實例之隔 — Instance isolation

二本並行。或共其全。或共其無。`BeagleTermPaths` 決之。

- 默（`default`）→ 共庫共伺。第二窗接既行之功。此 tmux 之本意。唯裝之本用之。
- 命名（`BEAGLETERM_INSTANCE=work`）→ 自有其庫。自有其 socket 域。自有其誌。互不相見。
- 開發之後端默為 `dev`（`start-backend.ps1`）。E2E 為 `e2e`。故不與裝之本共伺、共庫。
  `dev` 初啟無庫。則**複製**（非移）默之 `sessions.db` 一次。

**必二者俱隔。** 隔庫而共伺 → 一本猶可由所知之 id 及他本之 PTY。
隔 socket 而共庫 → 二伺同寫一桌之行。故實例之名唯一。不可分設二旗而致其歧。

**遠主亦隔。** 昔曰「遠伺恆為默」。故裝之本與開發之本共一 `~/.beagle-term`、一 socket、一部署鎖。
互見異版之伺。互請代之。一問無答。則一本跑於他本之伺上。今 `RemoteHostLayout` 主遠之布局：
默守舊徑（`~/.beagle-term`、`beagle-term` socket 域、`~/.beagle-term.deploy.lock`）。
命名者用 `~/.beagle-term-<名>`、`-<名>` socket 域、己之鎖。伺以 `env BEAGLETERM_INSTANCE=` 啟。
**戒**：host 腳本勿再手書 `.beagle-term`。勿以 `[w]orkspace-server` 之類 pkill — 殺盡諸實例之伺。
以裝之目錄為式（`[.]beagle-term-dev/…`）。
