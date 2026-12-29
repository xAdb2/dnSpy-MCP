# dnSpy MCP

[English](README.md)

讓 **Claude Code** 與 **OpenAI Codex** 直接操作 [dnSpy](https://github.com/dnSpy/dnSpy)：反編譯、搜尋、追蹤呼叫、用 C# 改寫方法、除錯 .NET 程式。
AI 用的就是你眼前這個 dnSpy 視窗，它看到什麼、改了什麼，你都看得到，也能用 dnSpy 的 Undo 復原。

```
Claude Code ─┐
             ├─ stdio ─> dnspy-mcp.exe ─ HTTP ─> dnSpy + dnSpy.MCP.x.dll
Codex ───────┘
```

`dnspy-mcp.exe` 是橋接程式，負責找到或啟動 dnSpy；`dnSpy.MCP.x.dll` 是 dnSpy 擴充功能，提供 53 個工具。

- **不必安裝任何 SDK**：不需要 .NET SDK、Visual Studio 或 Node.js，`dist\` 裡已有編譯好的檔案。
- **不必先開 dnSpy**：AI 第一次使用工具時會自動啟動；已經開著就直接連上。
- **不會動到原始檔**：所有修改都只在記憶體中，`save_assembly` 一律另存新檔。

## 快速開始

先下載 [dnSpy-net-win64.zip（v6.1.8）](https://github.com/dnSpy/dnSpy/releases/tag/v6.1.8)，解壓縮到這個資料夾的 `dnSpy-net-win64\`，再於這個資料夾開啟 PowerShell：

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RegisterClaude -RegisterCodex
```

這會把擴充功能複製到 `dnSpy-net-win64\bin\Extensions\dnSpy.MCP`，並登記到 Claude Code 與 Codex（只用其中一個就只加那個參數）。
dnSpy 放在別處時加上 `-DnSpyDir 'D:\tools\dnSpy-net-win64'`。

接著開一個**新的** Claude Code 或 Codex 工作階段，直接說：

> 分析 C:\samples\App.exe，告訴我授權檢查的邏輯在哪裡。

### 手動連接

先不加參數執行 `install.ps1`，它會印出含有正確路徑的指令。內容如下：

**Claude Code**

```powershell
claude mcp add --scope user dnspy -- "D:\dnSpyMCP\dnSpy-net-win64\bin\Extensions\dnSpy.MCP\dnspy-mcp.exe"
```

**Codex**：加到 `%USERPROFILE%\.codex\config.toml`

```toml
[mcp_servers.dnspy]
command = 'D:\dnSpyMCP\dnSpy-net-win64\bin\Extensions\dnSpy.MCP\dnspy-mcp.exe'
startup_timeout_sec = 30
tool_timeout_sec = 180
```

`tool_timeout_sec` 建議保留：Codex 預設 60 秒就放棄，而除錯時等待中斷點可能更久。
dnSpy 的 **MCP** 選單也能直接複製這兩段設定。

### 減少確認次數（Claude Code，選用）

只讀取資料的工具都以 `get_`、`list_`、`decompile_`、`search_`、`find_` 開頭，可以放心預先允許；修改與除錯仍會逐次詢問。
加到 `%USERPROFILE%\.claude\settings.json`：

```json
{
  "permissions": {
    "allow": [
      "mcp__dnspy__get_*", "mcp__dnspy__list_*", "mcp__dnspy__decompile_*",
      "mcp__dnspy__search_*", "mcp__dnspy__find_*", "mcp__dnspy__open_assembly"
    ]
  }
}
```

有使用者回報某些版本的 Claude Code 不會套用萬用字元；如果仍然每次詢問，請改列完整的工具名稱（例如 `mcp__dnspy__get_type`）。

## 可以這樣問

| 想做的事 | 範例 |
|---|---|
| 了解程式 | 「這個程式的進入點做了什麼？畫出主要類別的關係。」 |
| 找線索 | 「哪裡用到字串 `Invalid license`？往上追是誰呼叫的。」 |
| 看你正在看的東西 | 「解釋我在 dnSpy 目前選取的這個方法。」 |
| 整理混淆過的程式 | 「把 `a`、`b`、`c` 這些類別依用途重新命名。」 |
| 修改行為 | 「讓 `Check` 在失敗時把原因寫到 log，再另存成 App.patched.exe。」 |
| 動態分析 | 「執行程式，記錄每次呼叫 `Decrypt` 時的參數。」 |
| 讀大量程式碼 | 「把整個組件匯出成專案，找出所有網路連線的地方。」 |

## 工具

| 類別 | 工具 |
|---|---|
| 工作階段 | `get_status` `list_assemblies` `open_assembly` `close_assembly` `get_selection` `navigate_to` |
| 結構與資源 | `get_assembly_info` `list_namespaces` `list_types` `get_type` `list_resources` `get_resource` `extract_resource` |
| 反編譯 | `decompile_method` `decompile_type`（C#、VB、IL）`get_method_il` `export_project`（整個組件匯出成原始碼專案） |
| 搜尋 | `search_names` `search_strings` `search_code`（搜尋反編譯後的程式碼） |
| 關聯 | `find_references` `get_method_calls` `get_type_hierarchy` `find_implementations` |
| 修改 | `edit_method` `add_code`（C#）`patch_il` `set_method_return` `rename_members` `undo_edit` `list_edits` `save_assembly` |
| 中斷點 | `breakpoint_set`（條件、次數、記錄點）`breakpoint_list` `breakpoint_remove` `breakpoint_toggle` `debug_exceptions` |
| 執行控制 | `debug_start` `debug_attach` `debug_stop` `debug_status` `debug_continue` `debug_break` `debug_step` `debug_set_next` `debug_console` |
| 檢視狀態 | `debug_threads` `debug_stack` `debug_locals` `debug_evaluate`（C# 運算式）`debug_read_memory` `debug_modules` `debug_dump_module` |

成員可以用 `Ns.Type::Member` 或 token（`0x06000012`）指定。名稱打錯時，錯誤訊息會列出最接近的候選，AI 通常能自行修正。

### 修改與復原

- `edit_method` 可以改寫整個方法，也可以只給新的內容；能存取私有成員，也能順便加入輔助方法。編譯錯誤會標出 AI 所寫程式碼的行號。
- 每次修改都進入 dnSpy 的復原紀錄：你按 `Ctrl+Z` 或請 AI 用 `undo_edit` 都可以。
- **反編譯結果不一定完全等於原始碼**（例如可能少一個轉型）。`edit_method` 會列出新增與不再使用的成員，小改動建議用 `patch_il`。
- 有強式名稱的組件修改後，簽章就不再有效。.NET Framework 預設仍會載入完全信任的程式；若程式自行驗證簽章，就需要另外處理。

### 除錯

- `debug_start` 會**真的執行程式**。64 位元的 dnSpy 只能除錯 64 位元與 AnyCPU 程式，32 位元程式請改用 dnSpy-net-win32。
- 記錄點（`breakpoint_set` 的 `log` 參數）不會停下程式，適合觀察大量呼叫，例如 `log="解密 {input} → 長度 {input.Length}"`。
- 看 `Debug.WriteLine`／`Trace` 的輸出（.NET Framework）：在 `System` 組件的 `System.Diagnostics.DefaultTraceListener::internalWrite` 設記錄點 `{message,nq}`。
- 執行時才解密或載入的組件，用 `debug_modules` 找出來，再用 `debug_dump_module` 存檔並分析。

## 安全性

- 伺服器只接受本機連線（127.0.0.1），且需要隨機產生的權杖；橋接程式會自動讀取，不必手動設定。
- **分析來路不明的程式時，請在隔離的虛擬機中進行**，並保留修改與除錯工具的確認。被分析的程式可能藏有寫給 AI 看的文字，試圖影響它的行為。
- 只想讓 AI 閱讀：在 dnSpy 選單 **MCP** 取消勾選 *Allow Editing Tools* 與 *Allow Debugger Tools*。

## 設定

設定檔是 `%LOCALAPPDATA%\dnSpy.MCP\config.json`，第一次啟動時建立；同一資料夾也有記錄檔 `dnSpy.MCP.log`。

| 項目 | 預設 | 說明 |
|---|---|---|
| `port` | `13777` | 被占用時自動改用其他連接埠，橋接程式會自己找到 |
| `enabled` | `true` | 隨 dnSpy 啟動伺服器 |
| `allowEdit`、`allowDebug` | `true` | 是否開放修改、除錯工具（同 MCP 選單） |
| `bind`、`requireAuth`、`token` | `127.0.0.1`、`true`、隨機 | 改成其他位址會讓網路上的人也能連線，請務必保留權杖驗證 |

橋接程式的選項（放在登記指令的 `dnspy-mcp.exe` 之後）可用 `dnspy-mcp.exe --help` 查看，常用的有 `--dnspy <dnSpy.exe>`、`--no-autostart`、`--instance <pid>`。

## 疑難排解

先執行橋接程式的檢查，它會顯示設定、找到的 dnSpy 以及連線狀態：

```powershell
& '.\dnSpy-net-win64\bin\Extensions\dnSpy.MCP\dnspy-mcp.exe' --status
```

| 狀況 | 處理 |
|---|---|
| 客戶端沒有出現工具 | 開新的工作階段；Claude Code 用 `/mcp`，Codex 用 `codex mcp list` 檢查 |
| `install.ps1` 說 `In use` | 關閉 dnSpy，以及正在使用它的 Claude Code／Codex 工作階段 |
| 開了好幾個 dnSpy | 會連到其中一個；用 `--instance <pid>` 指定 |
| 工具逾時 | Codex 確認 `tool_timeout_sec = 180`；搜尋時指定 `assembly` 或 `namespace` |
| dnSpy 有 MCP 選單，但伺服器沒啟動 | 選單第一行會顯示原因；*Show Log* 看詳細記錄 |

## 從原始碼建置

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1          # 產生 dist\
python tests\e2e.py                                           # 端對端測試，約一分鐘（需要 Python 3.11 以上）
```

`build.ps1` 借用 dnSpy 內附的執行階段與 Roslyn 編譯器，所以不需要 SDK。測試使用獨立的暫存設定，不會動到你的 dnSpy、Claude Code 或 Codex 設定。

| 路徑 | 內容 |
|---|---|
| `src\dnSpy.MCP` | dnSpy 擴充功能：HTTP 伺服器、MCP 協定、所有工具 |
| `src\dnSpy.MCP.Bridge` | stdio 橋接程式 `dnspy-mcp.exe` |
| `tests` | 端對端測試與測試用的小程式 |

已在 Windows 11 的 dnSpy v6.1.8（dnSpy-net-win64）上測試。這個擴充功能用到 dnSpy 的內部類別，換用其他版本時請用 `build.ps1 -DnSpyDir <資料夾>` 重新建置；.NET Framework 版的 dnSpy 不支援。

## 解除安裝

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -Uninstall -RegisterClaude -RegisterCodex
```

安裝時指定過 `-DnSpyDir` 的話，這裡也要加上。設定檔留在 `%LOCALAPPDATA%\dnSpy.MCP`，不需要時可自行刪除。Codex 的 `config.toml` 在每次修改前都會備份成 `config.toml.before-dnspy`。

## 授權

dnSpy 採用 GPLv3。這個擴充功能會載入 dnSpy 並使用其內部類別，若要散布給他人，請遵守 dnSpy 的授權條款。
