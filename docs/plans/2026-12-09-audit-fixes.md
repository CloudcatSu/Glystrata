# Codex 稽核修正（2026/12/09）

2026/12/09 用 Codex CLI 唯讀稽核 v1.2.4（master 6513731），找到 16 項。Cloud 決定：第 9 項（Mac 版 ad-hoc 簽章、不公證）維持現狀，其他全部修。

- Mac 這邊：分支 `mac/audit-fixes`，已完成並通過 `swift test`（139 項）。
- Windows 這邊：這台 Mac 沒有 .NET，沒辦法建置和測試，交給 Windows 的 session 實作。下面第 1 節是兩邊共用的行為規格，Windows 照著做，兩邊才會一致。

## 1. 兩邊共用的行為

### 1-1 檔案被其他程式修改（稽核第 1、5 項）

「保留本機內容」是唯一能覆寫其他程式版本的答案，而且只對**當時看到的那個版本**有效。

| 使用者的動作 | 結果 |
|---|---|
| 重新載入 | 讀進磁碟版本。讀取失敗（檔案不見、編碼不支援）時顯示錯誤，**緩衝區保持原樣**，衝突仍然未決。 |
| 重新載入，但有未存修改、在「確定要捨棄嗎」按了否 | 衝突未決（不是保留本機內容），也不開比較視窗。 |
| 比較 | 開比較視窗，衝突未決。 |
| 保留本機內容 | 記下這個磁碟版本的 fingerprint，之後的存檔可以覆寫**這個**版本。磁碟又被改成別的版本時要再問。 |
| 關掉對話框（X、Esc） | Mac：Esc 不再對應任何按鈕，必須點選。Windows：X／Esc 一律當成「未決」，不可當成保留本機內容。 |

衝突未決時：
- 定時檢查不會對同一個版本一直重問。
- 自動儲存暫停，狀態列顯示 `status.externalPending`。
- 手動存檔（Ctrl+S／⌘S、關分頁選「儲存」、結束時選「儲存」）會再問一次；回答不是「保留本機內容」就不存。
- 每次一般存檔在寫入前都重新讀一次磁碟 fingerprint：等於上次讀寫的版本，或等於使用者同意覆寫的版本，才寫；否則不寫，回報「外部衝突」（不算存檔失敗、不跳錯誤），交給上面的流程處理。檔案已不存在時照常寫（等於把它放回去）。
- 另存新檔不做這個檢查：存檔對話框已經問過要不要取代。
- 重新載入成功、或存檔成功之後，「同意覆寫的版本」清掉。

Mac 的做法：`DocumentSession.acceptedDiskFingerprint`／`mayOverwrite`、`DocumentManager.enqueueSave` 寫入前的檢查、`SaveResult.isExternalConflict`、`AppModel.pendingExternalChanges` 與 `resolveExternalChange(of:askingAgain:)`。

### 1-2 另存新檔（稽核第 2 項）

- 目標路徑已經被**另一份**開著的文件使用 → 拒絕，不寫入，顯示 `error.saveTargetOpenElsewhere`。另存成自己目前的路徑照常允許。
- 寫入期間先保留目標路徑，兩份文件同時另存到同一個新檔，只有一份會成功。
- 關閉分頁時，只有當「路徑 → 文件」的對照仍指向這份文件，才移除那筆對照。

### 1-3 快照檔 `.gss`（稽核第 3 項）

讀、寫、刪除、搬移、設隱藏之前，先判斷文件旁那個 `.gss` 是什麼：

| 內容 | 判斷 | 處理 |
|---|---|---|
| 有 `kind` 欄位（匯出的設定檔） | 不是快照檔 | 讀／建快照／刪除全部：丟 `notSnapshotSidecar`，檔案完全不動；改名時不跟著搬；不設隱藏。 |
| `schemaVersion` 大於 1 | 較新版本 | 讀／建快照／刪除：丟 `snapshotSidecarTooNew`，檔案不動。 |
| 沒有 `snapshots` 陣列，或 JSON 壞掉 | 損壞 | 讀／建快照：丟 `corruptSnapshotSidecar`，檔案不動。**刪除允許**（這是從打不開的歷史脫身的方法）。 |
| 其餘 | 正常快照檔 | 照舊。 |

依據：每個版本寫出的快照檔都有 `snapshots`（清空時是直接刪檔），舊版命名（`.glystrata-snapshots.json`、`.mdeditor-snapshots.json`）的檔案也有，所以這個要求不會擋到舊檔。

### 1-4 有序清單接續（稽核第 14 項）

清單編號最多 9 位數（CommonMark 規定）。10 位數以上不算清單，按 Enter 不接續。這也避開了 `int.MaxValue` 加一變負數（Windows）／當掉（Mac）的問題。

### 1-5 新增的介面字串

兩邊的 key 相同：

| key | 繁體中文 | English |
|---|---|---|
| `status.externalPending` | 檔案已在外部變更，自動儲存已暫停（按 ⌘S 決定） | Changed by another program; auto-save paused (press ⌘S to decide) |
| `error.saveTargetOpenElsewhere` | 這個檔案正在另一個分頁中編輯，請先關閉那個分頁再另存到這裡。 | This file is being edited in another tab. Close that tab before saving over it. |
| `error.snapshotSidecarCorrupt` | 快照檔案格式損壞。 | The snapshot file is damaged. |
| `error.notSnapshotSidecar` | 文件旁邊同名的 .gss 檔案不是快照檔（可能是匯出的設定檔），Glystrata 沒有變更它。請把那個檔案改名或移走。 | The .gss file beside this document is not a snapshot file (it may be exported settings), so Glystrata left it unchanged. Rename or move that file. |
| `error.snapshotSidecarTooNew` | 這份文件的快照檔是較新版本的 Glystrata 建立的，這個版本無法安全修改它。請更新 Glystrata。 | This document's snapshot file was made by a newer Glystrata, which this version cannot safely change. Update Glystrata. |

Windows 版的 `status.externalPending` 把「⌘S」換成「Ctrl+S」。

另外 `dialog.externalChangeMessage` 後面加了一段說明（兩邊都要改）：

- 繁中：「…還是保留本機內容？」後面空一行，加「保留本機內容會在下次儲存時覆寫其他程式的版本；選「比較」則先暫停自動儲存，等你決定。」
- English: after "...keep the local content?", a blank line, then "Keeping the local content overwrites the other program's version at the next save; Compare pauses auto-save until you decide."

## 2. Mac 已完成（`mac/audit-fixes`）

| 稽核項目 | 做法 |
|---|---|
| 1 外部修改被覆寫 | 照 1-1。 |
| 2 另存新檔 | 照 1-2。 |
| 3 快照檔 | 照 1-3。 |
| 4 打包腳本可能打包舊版 | `build.sh`、`package.sh` 建置失敗就停；`package.sh` 先刪掉舊的 Release App，並比對新 App 的版號與 `project.yml`。在 worktree 實測過失敗和成功兩種情況。 |
| 6 區分大小寫的磁碟 | 路徑比對只有在不分大小寫的磁碟上才忽略大小寫。用暫時掛載的區分大小寫 APFS 映像實測過（測試要設 `GLYSTRATA_CASE_SENSITIVE_DIR` 才會跑）。 |
| 7 閱讀器圖片 | 用 `realpath` 追到真正位置再判斷是否在文件資料夾內，並從那個位置載入。 |
| 11 關分頁時存檔中又打字 | 存完再確認沒有新修改才關。 |
| 12 測試缺口 | 衝突、另存新檔、快照檔判斷的決策移到 GlystrataCore，加了 16 項測試。App 層的對話框流程還沒實機點過（下面第 4 節）。 |
| 13 工具鏈版本 | `Package.swift` 改成 swift-tools-version 6.2；README 寫明要 Xcode 26 以上。 |
| 14 清單編號 | 照 1-4。 |

順手做的：快照與存檔錯誤改走介面語言（原本寫死中文）。這包含先前延後的「`corruptSnapshotSidecar` 訊息沒走 localization」那一項。

## 3. Windows 待做

檔案與行號取自 Codex 報告（master 6513731）。

1. **外部修改衝突**：照 1-1。`src/Glystrata/MainWindow.xaml.cs:2829`（衝突檢查）、`:2893`（比較與自動儲存）、`:1992`（手動存檔）。重點：對話框按 X／Esc 不能變成保留本機內容；比較之後自動儲存不能接受那個版本；手動存檔要檢查。
2. **重新載入／比較遇到不支援的編碼會讓程式結束**：`UnsupportedTextEncodingException` 直接繼承 `Exception`，`MainWindow.xaml.cs:2931` 兩個分支只接 `IOException`。改成接住解碼與存取錯誤，緩衝區保持原樣，衝突仍未決。（`src/Glystrata.Core/Documents/FileCodec.cs:5`、`src/Glystrata/App.xaml.cs:177`）
3. **另存新檔**：照 1-2。`src/Glystrata.Core/Documents/DocumentManager.cs:136`（Save As）、`:88`（關閉）。
4. **快照檔**：照 1-3。`src/Glystrata.Core/Snapshots/SnapshotInfo.cs:20`、`SnapshotSidecarStore.cs:171`。
5. **Markdown 圖片路徑**：`src/Glystrata.Core/Markdown/MarkdownPreviewService.cs:69` 只比對字串，`src/Glystrata/Preview/WpfMarkdownRenderer.cs:502` 用原路徑載入。改成追到 reparse point（symlink、junction）的真正位置再判斷，並從那個位置載入。需要在 Windows 上實測 junction。
6. **Named pipe**：`src/Glystrata/App.xaml.cs:138`。限制只有目前使用者能連（`PipeSecurity`）；讀取加逾時、大小上限、路徑數上限，卡住的連線不能擋住之後的開檔。
7. **`publish.ps1 -SkipPublish` 可能把舊檔標成新版**：`scripts/publish.ps1:36`、`:84`。從 staging 裡的 `Glystrata.exe` 讀版號，與 `Directory.Build.props` 比對；檢查必要檔案（授權聲明等）都在；不符就失敗。
8. **清單編號**：照 1-4。`src/Glystrata/Editing/MarkdownTypingAssistant.cs:87`。
9. **檔案類型篩選字串沒翻譯**：`MainWindow.xaml.cs:1915`（開啟）、`:2023`（另存新檔）、`:2364`（還原快照）寫死英文。放進語系表，三個對話框共用同一份定義。Mac 的對照在 `mac/App/FileTypeChooser.swift:31`。
10. **精簡版（fdd）附的授權聲明說 runtime 包在 exe 裡**：`THIRD-PARTY-NOTICES.txt:69`、`src/Glystrata/Glystrata.csproj:21`、`Properties/PublishProfiles/win-x64-fdd.pubxml:3`。依版本別給不同說明，並核對完整版聲明裡寫的 runtime 版號。
11. **測試**：驗證程式（`tests/Glystrata.Verification/Program.cs:94`）補上 1-1 到 1-4 的情境，要同時檢查磁碟內容和緩衝區內容。Mac 的測試可以對照 `mac/Tests/GlystrataCoreTests/DocumentTests.swift`、`SnapshotTests.swift`。

## 4. 還沒做的驗證

- **Mac 實機操作**：外部修改對話框（比較 → 狀態列顯示暫停、自動儲存不覆寫 → ⌘S 再問 → 保留本機內容後存檔）、Esc 不再關掉對話框、另存到已開啟的檔案。2026/12/09 稽核修正當下螢幕鎖著，沒辦法操作介面。
- **兩邊互通**：Windows 改完後，確認雙方都認得對方的 `.gss`，也都會拒絕對方匯出的設定檔。
