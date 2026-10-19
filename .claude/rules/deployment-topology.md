---
paths:
  - "src/BeagleTerm/Pty/Transport/WorkspaceConnection.cs"
  - "src/BeagleTerm.Core/Utilities/ServerDeployment.cs"
  - "tests/playwright/fixtures/ssh/**"
---

# 遠端進程伺之兩路

遠端進程伺有兩進制。各有其用。不可混淆。

## 兩路

| 路 | 目錄 | 遠端需求 | 何時用 |
|---|---|---|---|
| 有框（FD） | `linux-x64-fd` | .NET 10+ 必備 | 遠端有 dotnet |
| 自足（SC） | `linux-x64` | 無需 dotnet | 遠端無 dotnet |

FD 路為框架依賴建置（`BeagleTerm.SessionServer.dll`）。SC 路為自足建置（`BeagleTerm.SessionServer` 原生可執行）。

## 探針之律

連時探遠端 dotnet。腳本如下：

```bash
command -v dotnet 2>/dev/null || ls /usr/local/bin/dotnet /usr/bin/dotnet /usr/share/dotnet/dotnet 2>/dev/null | head -1
dotnet --list-runtimes | grep '^Microsoft[.]NETCore[.]App 10[.]'   # DOTNET_VERSION = those versions comma-joined, else MISSING
```

`ServerDeployment.IsDotNetCompatible(versionOutput)` 判之。輸入乃已裝 Microsoft.NETCore.App 10.x 執行期之列（非 SDK 版：新 SDK 未必附 10 執行期）。有主大版恰為 10 者則返真；11 以上、10.0.0 預覽版皆返偽。版本字串「MISSING」或空白亦返偽。

真則取 FD 目錄（`FindEmbeddedServerDir(rid, frameworkDependent: true)`）。假則取 SC 目錄（`FindEmbeddedServerDir(rid)`）。不得望遠端常備 dotnet。探針為證。

## 啟動之別

FD 路：`dotnet ~/.beagle-term/BeagleTerm.SessionServer.dll --daemon`

SC 路：`~/.beagle-term/workspace-server --daemon`

原因：FD 路之 apphost 依本地目錄解執行期。非系統裝置之 dotnet。故須顯式呼 `dotnet`。

## 實例之目錄

上列 `~/.beagle-term` 乃**默實例**之徑（裝之本）。命名之實例（開發 `dev`、E2E `e2e`）用
`~/.beagle-term-<名>`。哈希、socket 域、部署鎖、pid、伺之誌（`server.log`）皆隨之。啟時前綴 `env BEAGLETERM_INSTANCE=<名>`。
徑由 `RemoteHostLayout` 出。勿手書。誌徑伺自算（`ServerLog`），故目錄之律居 `BeagleTermPaths.ServerDirNameFor`，二者共之。
昔命名實例之誌為 `~/.beagle-term/server-<名>.log`，居默實例之目錄。默實例 WSL 重佈則刪之。今各居其目錄。重佈清目錄而存 `*.log`。E2E 治具預佈於 `~/.beagle-term-e2e`（`fixtures/remote-layout.ts`）。

## 哈希陳舊

連時讀遠端哈希：FD 路讀 `.version-fd`，SC 路讀 `.version`。與本地內置 `.hash` 檔比對。不匹則重佈。匹則跳佈置步。即啟守護程序。兩路各有獨立哈希檔。勿混讀。

## 治具拓撲

| 埠 | 容器 | .NET | 二進制路 |
|---|---|---|---|
| 2232 | beagleterm-ssh-fixture | 有 | linux-x64-fd |（埠 2232 非 2222：避主機 portproxy 佔 2222）
| 2223 | beagleterm-ssh-password | 有 | linux-x64-fd |
| 2224 | beagleterm-ssh-multiauth | 有 | linux-x64-fd |
| 2225 | beagleterm-ssh-noserver | 有 | 無（測無服端） |
| 2226 | beagleterm-ssh-ed25519 | 有 | linux-x64-fd |
| 2227 | beagleterm-ssh-ecdsa | 有 | linux-x64-fd |
| 2228 | beagleterm-ssh-passphrase | 有 | linux-x64-fd |
| 2229 | beagleterm-ssh-nodotnet | 無 | linux-x64（SC） |

## 律

- 勿假遠端備 dotnet。探針為證。
- 勿混 FD 與 SC 二進制。各路獨立。各有其 E2E 覆蓋。
- 哈希陳舊則重佈。兩路連時皆需檢查。
- 新容器治具：明示有無 dotnet。明示 FD 或 SC。
- `IsDotNetCompatible` 為唯一判斷點。勿於他處重判。
