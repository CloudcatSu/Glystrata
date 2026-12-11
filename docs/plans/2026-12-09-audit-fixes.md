# Codex 稽核修正（2026/12/09）

2026/12/09 用 Codex CLI 唯讀稽核 v1.2.4（master 6513731），找到 16 項。Cloud 決定：第 9 項（Mac 版 ad-hoc 簽章、不公證）維持現狀，其他全部修。

- Mac 這邊：分支 `mac/audit-fixes`（PR #11），已完成並通過 `swift test`（2026/12/10 對齊後 144 項）。
- Windows 這邊：分支 `win/audit-fixes`（PR #12）。2026/12/10 Cloud 逐行比對兩個 PR，差異一律選定一邊，結果寫進下面 1-1 與 1-3 的「細節」。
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
| 關掉對話框（X、Esc） | 兩邊一致：當成「未決」，不可當成保留本機內容。自動儲存維持暫停、磁碟不被覆蓋、狀態列仍顯示 `status.externalPending`，⌘S（Windows 是 Ctrl+S）會再問。Mac 的對話框沒有 X，Esc 不對應任何按鈕，而是收起對話框、回傳未決（2026/12/11 起；之前 Esc 無效）；只有第三個按鈕（保留本機內容）的回傳值算保留，其他任何回傳值（包括非預期的）都當成未決。對話框要顯示檔名。 |

衝突未決時：
- 定時檢查不會對同一個版本一直重問。
- 自動儲存暫停，狀態列顯示 `status.externalPending`。
- 手動存檔（Ctrl+S／⌘S、關分頁選「儲存」、結束時選「儲存」）會再問一次；回答不是「保留本機內容」就不存。
- 每次一般存檔在寫入前都重新讀一次磁碟 fingerprint：等於上次讀寫的版本，或等於使用者同意覆寫的版本，才寫；否則不寫，回報「外部衝突」（不算存檔失敗、不跳錯誤），交給上面的流程處理。檔案已不存在時照常寫（等於把它放回去）。
- 另存新檔不做這個檢查：存檔對話框已經問過要不要取代。
- 重新載入成功、或存檔成功之後，「同意覆寫的版本」清掉。

細節（2026/12/10 兩邊對齊後的最終答案）：

- **保留本機內容，但文件沒有未存修改**：只記下同意覆寫的版本，不存檔。之後真的存檔（例如按 ⌘S／Ctrl+S，即使沒有修改也會寫）才用本機內容覆寫那個版本。若是手動存檔途中問到並選了保留本機內容，那次存檔照常寫入。
- **自動儲存前遇到磁碟版本變了**：沒問過的新版本 → 跳出詢問；已經問過、還未決的同一個版本 → 不再問，只暫停自動儲存（狀態列 `status.externalPending`）。寫入前那一刻才發現被改（回報外部衝突）→ 這次不寫，**不自己進重試流程**，交給定時檢查去問（重試 2 輪只屬於手動存檔）。
- **定時檢查問到、選了保留本機內容**：有未存修改 → 立刻重新排程自動儲存（先前可能因為未決而暫停）。
- **fingerprint 與內容來自同一次開檔**：開檔、重新載入時，檔案內容和 fingerprint 要從同一個開啟的檔案取得（Mac 用 `fstat`），不能先讀內容再另外讀路徑的 fingerprint；否則中間被換成別的版本時，會把沒載入的版本當成可以覆寫的版本。
- **讀不到磁碟 fingerprint**：
  - App 層（決定要不要問）：讀不到就不問，交給存檔本身處理。**存檔進行中或讀不到 fingerprint（包括檔案暫時不見）時，既有的未決狀態不清掉**：同一個版本放回來時不再問，自動儲存繼續暫停；手動存檔照常進行，由存檔核心決定。
  - 存檔核心（寫入前的檢查）：檔案不存在 → 照常寫（放回去）。檔案存在但讀不到 fingerprint（被鎖住、沒有權限）→ **不寫**，當作一般存檔失敗並顯示錯誤，文件保持未存狀態。
- **手動存檔的重試**：問完、寫入前又被改（外部衝突）→ 回頭再問一次，**最多 2 輪**。2 輪都衝突 → 標成未決（狀態列顯示 `status.externalPending`），回傳存檔失敗，不另外跳錯誤。未決記的是使用者**最後看到**的版本，不是最新版本，所以定時檢查仍會對那個沒看過的新版本跳出詢問。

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

細節（2026/12/10 兩邊對齊後的最終答案）：

- **嚴格 JSON**：`.gss` 只接受標準 JSON，不接受註解、結尾逗號（機器寫的檔不會有）。不合格就是損壞。設定檔匯入另當別論，那是人可能手改的檔。Mac 注意：Foundation 的解析器即使關掉 JSON5 也接受結尾逗號，所以另外掃描擋掉（`CoreJSON.hasTrailingComma`）。
- **寫入前一律檢查**：所有寫入快照檔的路徑（包括核心層直接寫入的公開方法，不只「讀 → 改 → 寫」那條）在寫之前都先判斷既有檔案：不是快照檔、較新版本、損壞 → 丟對應的錯、不寫、檔案不動（2026/12/10 Cloud 決定損壞也不覆寫）。只有「刪除全部」可以清掉損壞的快照檔。
- **讀不到內容（無法判斷種類）**：刪除全部、寫入一律不動、丟錯（2026/12/10 Cloud 決定照 Mac）。看不出是什麼檔，就不要刪掉或原子替換它。
- **欄位名不分大小寫**：判斷 `kind`、`schemaVersion` 時不分大小寫（`"Kind"`、`"SchemaVersion"` 也算），與 System.Text.Json 的 `PropertyNameCaseInsensitive` 一致。同名欄位有好幾種大小寫時，**任何一個**大於 1 就算較新版本；版本號不是整數（例如 `1.5`）也算較新版本，不可截成 1。
- **編碼**：先依 BOM 把檔案解成文字（UTF-8 有無 BOM、UTF-16 LE、UTF-16 BE），嚴格 JSON 的檢查（包括結尾逗號）都在解碼後的文字上做。
- **改名、設隱藏**：讀不到內容的 `.gss` 也不動（不跟著文件改名搬走、不改隱藏屬性），與不是快照檔的檔案相同。舊命名的快照檔仍是先搬成 `.gss` 再判斷（見第 5 節已知限制）。
- **快照紀錄視窗**：讀取失敗時清單清空、按鈕停用（包括「建立快照」）；但原因是**損壞**時「刪除全部」保持可用，確認後才刪。原因是不是快照檔、較新版本、讀不到內容時「刪除全部」停用。Mac 的判斷在 `SnapshotPresentation.canDeleteAll`。
- **自動快照遇到不能用的快照檔**（不是快照檔、較新版本、損壞）：把「上次快照的文字」設成目前文字，等文字再改了才再試，不在每次計時都重試。其他錯誤（例如磁碟滿）照舊下次再試。

依據：每個版本寫出的快照檔都有 `snapshots`（清空時是直接刪檔），舊版命名（`.glystrata-snapshots.json`、`.mdeditor-snapshots.json`）的檔案也有，所以這個要求不會擋到舊檔。

### 1-4 有序清單接續（稽核第 14 項）

清單編號最多 9 位數（CommonMark 規定），而且只認 ASCII 的 `0`–`9`（全形或其他文字的數字不算）。10 位數以上不算清單，按 Enter 不接續。下一個編號會變成 10 位數時（非空的 `999999999.`、`999999999)` 項目）也不接續，按 Enter 只是一般換行。空的 `999999999.` 項目按 Enter 仍照一般空項目處理（清掉那個標記）。這也避開了 `int.MaxValue` 加一變負數（Windows）／當掉（Mac）的問題。

### 1-4b 對話框顯示檔名（2026/12/10 Cloud 決定）

下面四個針對單一文件的對話框，說明文字一律是「檔名」、空一行、再接原本的訊息（`檔名\n\n訊息`），兩邊格式相同：

- 檔案被其他程式修改（原本就有）
- 結束 App 時的未儲存變更
- 關閉分頁時的未儲存變更
- 重新載入前的捨棄確認

檔名是分頁上顯示的名稱，不含未存修改的標記；未命名文件用 `document.untitled`（「未命名」）。結束 App 逐份詢問時，先切到那份文件再問。這只改顯示，儲存與衝突的判斷不變。Mac 的組字在 `DialogText`。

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
| 11 關分頁時存檔中又打字 | 存完再確認沒有新修改才關。結束 App 時也一樣：逐份詢問完，再檢查一次有沒有在等其他文件存檔時又被改過的文件（2026/12/10 Codex review 後補）。詢問某份文件前，先等它進行中的存檔寫完。選了「捨棄」的文件立刻取消已排程的自動儲存；已排在存檔佇列裡的自動儲存，輪到時會再確認一次，所以也不會寫入；若捨棄之後內容又被改，會再問一次。取消結束時恢復正常。 |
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

- **Mac 實機操作**：外部修改對話框（比較 → 狀態列顯示暫停、自動儲存不覆寫 → ⌘S 再問 → 保留本機內容後存檔）、Esc 收起對話框後維持未決、另存到已開啟的檔案。2026/12/09 稽核修正當下螢幕鎖著，沒辦法操作介面。
- **兩邊互通**：
  - Windows 那半：`tests/Glystrata.Verification/AuditVerification.cs` 的 `MacInterop`（用 `docs/reference/mac-snapshots/` 的 Mac 樣本）。
  - Mac 那半，2026/12/10 完成：`mac/Tests/GlystrataCoreTests/WindowsInteropTests.swift`。樣本照 `win/audit-fixes` c2b30f0 的寫法逐字構造（System.Text.Json 縮排、CRLF、`kind` 加在最後、小寫 GUID、7 位小數時間、`notice` 在最前、`sourcePath` 是 Windows 路徑）。
    - Windows 匯出的設定檔放在 `notes.md.gss`：讀、建快照、刪除全部都丟 `notSnapshotSidecar`；改名不搬、不設隱藏；檔案逐位元組相同、修改時間不變。
    - Windows 寫的快照檔（3 筆）：Mac 讀到全部 3 筆、備註、文字（含 CRLF）、編碼、fingerprint；新增一筆後寫回，仍是有效格式（無 `kind`、`schemaVersion` 1、每筆欄位與數字代碼齊全），再讀回 4 筆，原本 3 筆的 id、文字、備註不變。
    - 已知差異（不影響功能）：Mac 寫回時把 .NET 的 7 位小數時間截成毫秒。快照時間與 fingerprint 時間兩邊都只用來排序與顯示，不拿來比對。

## 5. 已知限制（兩邊一致，之後另列設計議題）

2026/12/10 Codex review PR #11 時找到，Cloud 決定這次不修。兩邊行為相同。

| # | 限制 | 影響 | 未來可能的修法 |
|---|---|---|---|
| 1 | 存檔時「重讀 fingerprint」到「原子替換檔案」之間有時間窗（兩邊都先比對，再編碼、寫暫存檔、替換）；存檔完成後的 fingerprint 是從目標路徑重讀的。 | 別的程式剛好在這個時間窗內寫入，它的版本會被蓋掉，不會跳衝突。替換後、重讀前有人寫入時，那個版本會被記成本機剛存的版本，之後的外部檢查認不出來。 | 先把內容寫進暫存檔，替換前一刻再比一次；或改用系統提供的條件式替換或檔案協調機制（Mac `NSFileCoordinator`）。 |
| 2 | fingerprint 只看長度與修改時間。 | 同步或還原工具換了內容、長度剛好相同、又保留原本的修改時間時，會被當成同一版而直接覆寫。 | 改用內容雜湊（讀檔與存檔時算），或至少在長度與時間相同時再比對雜湊。 |
| 3 | 路徑 key 只做字面比對，不解析資料夾 symlink（Windows 為 junction）。 | 透過指向同一資料夾的 symlink，另存到另一個分頁開著的檔案時擋不到，兩份文件會輪流覆寫同一個檔。 | 算 key 時把上層資料夾解析成實際位置（目標檔還不存在時也要），顯示用的路徑另外保留。 |
| 4 | 另存新檔寫入期間，從 Finder／檔案總管開啟同一個目標檔時，開檔不檢查保留表。 | 可能短暫出現兩份同路徑的文件；另存完成後其中一份會失去路徑對照。 | 開檔與其他改變路徑歸屬的動作也要遵守另存新檔的保留，等寫入與換 key 完成。 |
| 10(i) | 舊命名的快照檔（`.glystrata-snapshots.json` 等）會先搬成 `.gss`，再判斷種類。 | 若舊命名下其實是別種檔案，會先被改名才報錯。設定檔不會用這些名稱，實際上幾乎不會發生。 | 搬移前先判斷種類，不是快照檔就不搬。 |
| 13 | （僅 Mac 實作細節）閱讀器判斷圖片是否在文件資料夾內時，兩端路徑各自依所在磁碟決定要不要忽略大小寫。 | 文件在不分大小寫的磁碟、圖片在掛載於其下的分大小寫磁碟時，可能誤判成「不在資料夾內」而不顯示圖片。失敗方向是安全的。 | 比對共同的上層資料夾時用同一套規則，或比對資料夾的實際身分（inode／volume ID）。 |

### Windows 限定

2026/12/10 Codex review PR #12 時找到，Cloud 決定這次不修。編號是 Windows 那份 Codex 報告的項次，加 W 區別。

| # | 限制 | 影響 | 未來可能的修法 |
|---|---|---|---|
| W1 | （第 1 項在 Windows 的寫入細節）暫存檔用 `WriteThrough` 寫入並 `FlushAsync`，時間窗因此較長；要用 `File.Replace` 還是 `File.Move`，是寫完暫存檔才看目標存不存在決定的。 | 第 1 項的時間窗在慢速磁碟上可達數百毫秒。目標檔在寫暫存檔期間才被別的程式建立時，會直接被替換，不跳衝突。 | 同第 1 項；另外在決定 `Replace`／`Move` 時一併重比 fingerprint，替換時用 `File.Replace` 的備份參數保留被換掉的檔案。 |
| W2 | 閱讀器的圖片檢查有兩個獨立的缺口：(a) 解析後的路徑一律不分大小寫比對；(b) `RealPath` 確認完就關掉 handle，WPF 之後再依路徑重新開檔。 | (a) 只在啟用大小寫區分的 NTFS 資料夾裡發生：`Docs` 內的 junction 指向同層的 `docs` 時仍會通過檢查。(b) 確認與讀取之間路徑元件可被換掉；不一定要惡意程式，同步工具或整理資料夾剛好在這時搬動也會發生，結果是讀到別的檔案或讀不到。 | 依資料夾實際的大小寫設定比對；從通過檢查的同一個 handle 讀圖片，不再依路徑重開。 |
| W3 | `scripts/publish.ps1 -SkipPublish` 的來源核對只比 exe `ProductVersion` 的版號部分（去掉 `+` 後面的 commit），不驗證 commit；必要檔案清單與 exe 大小只用來辨識發行變體（含不含 runtime）。 | staging 留著同版號的舊建置（例如 master 上的 1.2.4）時，會被當成這次的產物打包。 | 建置時把 commit 寫進產物（例如 `SourceRevisionId`），打包時比對；或 `-SkipPublish` 只接受同一次執行剛建好的產物。 |
| W4 | 另存新檔在取得文件的存檔鎖之前就改了 `FilePath`，寫入時再從文件讀路徑；保留表每個目的地只記一筆。 | 同一份文件的存檔（例如自動儲存）還在寫、又另存到 B，排隊期間再另存到 C：第一次另存拿到鎖後可能把內容寫進 C，卻以 B 登記並回報 B 成功，B 實際上沒寫。同一份文件連續兩次另存到同一個目的地時，第一次結束就會移除第二次仍需要的保留。需要兩次另存（或存檔加另存）在寫入期間重疊，一般操作很難做出來。已擋掉的部分：只在文件仍開著時登記、只在路徑沒被另一次改掉時還原。 | 像 Mac 一樣把目的地當成該次存檔的參數，寫入成功後才在存檔鎖內改路徑與路徑對照；保留表跟著個別的另存操作走。 |
| W5 | 存檔在背景寫完、解除「存檔中」之後，要等 UI 執行緒接手才清掉外部變更的「暫停」與提示紀錄；中間這段時間，週期補查或切回 App 的檢查可以插進來。 | 事件順序：存檔寫完 → 外部程式又改了檔案 → 補查看到新版本並跳出提示（提示會跑訊息迴圈）→ 存檔的後續處理在提示開著時清掉提示紀錄 → 之後對同一個版本再問一次。這段間隔的長短取決於 Dispatcher 多忙，不是固定幾毫秒。 | 在同一次 Dispatcher 操作裡套用存檔結果並解除暫停，並用 fingerprint 限定存檔結果只能清掉它自己寫的那個版本的狀態。 |
| W6 | 外部變更的「暫停」狀態只以文件（session）記錄，不記是哪個路徑的哪個版本；文件暫停中手動存檔時，即使另存正在寫入也會再問一次。 | 文件 A 暫停中、另存到已存在的 B 還在寫入時按 Ctrl+S，會拿 B 上還沒被替換的舊內容當成外部修改來問；若選「重新載入」，另存開始後輸入的文字會被丟掉。需要另存寫入期間剛好手動存檔。 | 暫停狀態綁定路徑與 fingerprint；手動存檔遇到進行中的另存時，等它完成再判斷要不要問。 |
| W7 | 結束 App 時最多等進行中的寫入 10 秒，逾時仍會繼續拆除。 | 大檔案存在慢速磁碟或網路磁碟上超過 10 秒時，程式可能在暫存檔替換前結束：原檔不受影響（先寫暫存檔），但這次存檔沒有完成。另存若在等待期間失敗，事先記下的工作階段可能已含尚未寫成的新路徑。 | 等待回報是否排空；逾時時保留視窗讓使用者決定繼續等或放棄，並在寫入結束後才記下工作階段。 |
| W8 | 驗證程式的「結束時等寫入」測試，在拆除後又等了一次寫入。 | 即使 `WaitForWritesAsync` 提早返回，只要寫入最後成功，測試仍會通過，抓不到這種退化。只影響測試的偵測力，不影響程式行為。 | 用可控的寫入屏障：先確認寫入受阻時等待尚未完成，解除後再確認等待返回時檔案已完整寫入。 |
| W9 | 結束 App 時逐份詢問「尚有未儲存變更」，對話框的 owner 是該文件所在的視窗；文件只在浮動視窗時，owner 就是那個浮動視窗。浮動視窗的關閉請求會走關閉分頁的流程（`CloseView`），而結束的詢問迴圈沒有另設旗標擋住它。 | 結束的提示還開著時，若那個浮動視窗收到 `WM_CLOSE`，可能進入關閉分頁的流程，對同一份文件再問一次，甚至在原提示結束前關掉它的 owner。實際上很難觸發：`ShowDialog` 會停用 App 的其他視窗，使用者沒辦法用滑鼠或鍵盤關掉那個浮動視窗，只有外部程式直接送 `WM_CLOSE` 才可能發生。 | 進入結束流程時設一個「正在確認結束」旗標，期間浮動視窗的關閉請求與背景檢查一律略過，取消結束時清除。 |
| W10 | 結束 App 逐份詢問時，已按「儲存」的文件在整個結束流程完成前，分頁的修改標記沒有即時更新。 | 只是外觀：檔案在磁碟上已經存好，App 結束後標記就消失；但詢問下一份文件時，前一份的分頁還留著「•」，可能讓人誤以為沒存成功。 | 每份文件儲存成功後立刻更新它的修改標記（或在詢問迴圈裡重繪分頁），之後合適時處理。 |
