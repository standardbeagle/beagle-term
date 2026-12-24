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

客斷。唯釋其主權。勿殺其會話。詳見 `guide/agent-chats`。

- 新增 per-connection 之資源時。問：客斷。此物當釋抑當滅。
  agent、PTY、runspace — 皆當釋。watcher、db 連、file watch — 當滅。
- 唯**已歿**之 agent 可掃。已離而尚存者。永不掃。

## 橋為壽之界 — The bridge is the lifetime boundary

跑於會話伺者。越 GUI 而存。跑於 GUI 內者。與 GUI 俱歿。
故勿以 `ConnectionKey != "local"` 之類分支。非僅犯 `session-bridge-first` 之律。實奪本地會話之壽。
`LocalAcpChannel`（GUI 內）唯為無橋之退路。非對等之選。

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

閉一桌之籤。乃離也。非殺也。詳見 `guide/desktop-shutdown`、`guide/desktop-layout`。

- `desktop:close` → 離之。程、繫、布局皆存。會話續行。
- `desktop:shutdown` → 先止其功。後忘其桌。序不可倒。先忘。則無從知所當止者為何。
- 保「至少一桌」之數。當數**已附**者。非數其列。離末籤而其行猶在。若數其列。則用者得一空窗。

## 實例之隔 — Instance isolation

庫與 socket 域。**必二者俱隔**。遠主亦然。故實例之名唯一。不可分設二旗。詳見 `guide/instances-and-paths`。

host 腳本之徑由 `RemoteHostLayout` 出。勿手書 `.beagle-term`。勿以 `[w]orkspace-server` 之類 pkill — 殺盡諸實例之伺。
以裝之目錄為式（`[.]beagle-term-dev/…`）。
