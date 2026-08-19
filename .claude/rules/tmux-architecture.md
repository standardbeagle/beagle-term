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
- `*.list` / `*.attach` / `*.detach` — acp、ai、copilot 三面皆備。
- `attach` 先發 `acp.created`（繫新 correlationId）。後重播。前端未繫則棄訊。序為要。
- 唯 **已歿** 之 agent 隨時而掃（`PruneExited`）。已離而尚存者。永不掃。掃之即此患。

**戒**：新增 per-connection 之資源時。分主權與壽。問：客斷。此物當釋抑當滅。
agent、PTY、runspace — 皆當釋。watcher、db 連、file watch — 當滅。

## 橋為壽之界 — The bridge is the lifetime boundary

跑於會話伺者。越 GUI 而存。跑於 GUI 內者。與 GUI 俱歿。

故 `ConnectionKey != "local"` 之類分支。非僅犯 `session-bridge-first` 之律。實奪本地會話之壽。
`/acp` 於 WSL 存而於本地歿。同一命令。異其果。今 `AcpMessageHandler.ResolveChannel` 與
`AiChatMessageHandler.ResolveRemoteContext` 皆不驗 local。有 bridge context 即經橋。
`LocalAcpChannel`（GUI 內）唯為無橋之退路。降級之道。非對等之選。

## 遷狀

- 成：PTY 會話居伺。附離之。
- 成：agent 談（`/acp`、Copilot）越斷線而存。經 `AgentSessionJournal` 附離之。
- 成：本地 `/acp` 與 Copilot 經 LocalSessionBridge。與遠同壽。
- 成：桌 → agent 會話之繫（`desktop_pty_sessions.kind`）。重載可復。
- 阻：桌布局、執行史（候 LocalSessionBridge）。
