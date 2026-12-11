using Glystrata.Core.Documents;
using Glystrata.Core.Snapshots;

namespace Glystrata.Verification;

/// <summary>
/// The shared behaviour from the 2026/12/09 audit fixes (docs/plans/2026-12-09-audit-fixes.md,
/// sections 1-1 to 1-3), checked on both the file on disk and the buffer.
/// </summary>
internal static class AuditVerification
{
    public static void Run(string root)
    {
        var directory = Path.Combine(root, "audit");
        Directory.CreateDirectory(directory);
        ExternalChange(directory);
        SaveAsTarget(directory);
        SnapshotSidecarKinds(directory);
        SaveRaces(directory);
        DialogNames(directory);
        LockedSidecarHistory(directory);
        LockedSidecarMessage(directory);
    }

    /// <summary>Opening the snapshot history of a document whose .gss another program holds locked: the
    /// read fails before the window is on screen, which used to put up the message with a never-shown
    /// owner and bring the app down. The window must open with every button off, the message waiting.</summary>
    private static void LockedSidecarHistory(string directory)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                LockedSidecarHistoryOnSta(directory);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    /// <summary>A .gss another program holds open exclusively is described in the interface language,
    /// not with .NET's English "being used by another process".</summary>
    private static void LockedSidecarMessage(string directory)
    {
        var path = Path.Combine(directory, "locked-message.md");
        File.WriteAllText(path, "text");
        var sidecar = SnapshotSidecarStore.GetSidecarPath(path);
        File.WriteAllText(sidecar, "{\"schemaVersion\":1,\"snapshots\":[]}");
        Exception? failure = null;
        using (new FileStream(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                new SnapshotService().ListAsync(path).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }

        VerificationAssert.True(failure is IOException, $"鎖住的快照檔應讀取失敗（IOException）：{failure?.GetType().Name}");
        var localization = new Glystrata.Services.LocalizationService();
        VerificationAssert.Equal(localization.Get("error.snapshotSidecarLocked"), localization.Describe(failure!), "鎖住的快照檔應顯示中文訊息。");
        VerificationAssert.True(localization.Describe(failure!).Contains("另一個程式"), "中文訊息應說明被另一個程式使用。");
        localization.Apply(Glystrata.Core.Persistence.AppLanguage.English);
        VerificationAssert.True(localization.Describe(failure!).StartsWith("The snapshot file (.gss) is locked"), "英文介面應顯示英文版訊息。");
        VerificationAssert.Equal("other", localization.Describe(new IOException("other")), "其他 IOException 仍顯示原訊息。");
    }

    private static void LockedSidecarHistoryOnSta(string directory)
    {
        var application = System.Windows.Application.Current ?? new System.Windows.Application();
        // The window's title bar loads the app's icon from "pack://application:", which means the
        // resource assembly. WPF fixes that to the running exe (this one) before any code can set it, so
        // point it at the app assembly directly.
        typeof(System.Windows.Application)
            .GetField("_resourceAssembly", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .SetValue(null, typeof(Glystrata.Views.SnapshotHistoryWindow).Assembly);
        // The app's styles, as App.xaml merges them.
        application.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Glystrata;component/Resources/Themes/Light.xaml")
        });
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
        Exception? unhandled = null;
        dispatcher.UnhandledException += (_, e) =>
        {
            unhandled ??= e.Exception;
            e.Handled = true;
        };

        var path = Path.Combine(directory, "locked-history.md");
        File.WriteAllText(path, "text");
        var sidecar = SnapshotSidecarStore.GetSidecarPath(path);
        File.WriteAllText(sidecar, "{\"schemaVersion\":1,\"snapshots\":[]}");
        var before = File.ReadAllBytes(sidecar);
        using var manager = new DocumentManager();
        var view = manager.OpenView(path, Guid.NewGuid());

        Glystrata.Views.SnapshotHistoryWindow window;
        using (new FileStream(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            window = new Glystrata.Views.SnapshotHistoryWindow(view, new SnapshotService(), new Glystrata.Services.LocalizationService(), 20);
            // Let anything the first refresh posted run.
            var frame = new System.Windows.Threading.DispatcherFrame();
            dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () => frame.Continue = false);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }

        VerificationAssert.True(unhandled is null, $"快照檔被鎖住時開快照紀錄不應丟出例外（App 會當掉）：{unhandled?.Message}");
        foreach (var name in new[] { "DeleteAllButton", "CreateSnapshotButton", "CompareButton", "RestoreButton", "DeleteButton" })
        {
            var button = (System.Windows.Controls.Button)window.FindName(name);
            VerificationAssert.True(!button.IsEnabled, $"快照檔讀不到時 {name} 應停用。");
        }
        window.Close();
        VerificationAssert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(sidecar)), "讀不到的快照檔內容不應被改動。");
    }

    /// <summary>Questions about one document name it first: "name\n\nmessage", the name as on its tab
    /// (no modified mark), "Untitled" in the interface language for a document never saved.</summary>
    private static void DialogNames(string directory)
    {
        var path = Path.Combine(directory, "命名測試.md");
        File.WriteAllText(path, "text");
        using var manager = new DocumentManager();
        var named = manager.Open(path);
        named.TextDocument.Text = "edited";
        var untitled = manager.CreateUntitled(Guid.NewGuid(), null).Document;
        untitled.TextDocument.Text = "new";

        var localization = new Glystrata.Services.LocalizationService();
        var message = localization.Get("dialog.unsavedMessage");
        VerificationAssert.Equal($"命名測試.md\n\n{message}", localization.AboutDocument(named, message), "有檔名的文件：訊息應為「檔名、空一行、原訊息」，不含修改標記。");
        VerificationAssert.Equal($"未命名\n\n{message}", localization.AboutDocument(untitled, message), "未命名文件應以「未命名」開頭。");
        localization.Apply(Glystrata.Core.Persistence.AppLanguage.English);
        var english = localization.Get("dialog.reloadDiscardMessage");
        VerificationAssert.Equal($"Untitled\n\n{english}", localization.AboutDocument(untitled, english), "英文介面的未命名文件應以 Untitled 開頭。");
        VerificationAssert.Equal($"命名測試.md\n\n{english}", localization.AboutDocument(named, english), "英文介面下檔名不翻譯。");
    }

    /// <summary>Codex round 2: a keystroke during a save stays unsaved, quitting mid-write does not throw,
    /// and a reload pairs the text it read with that same version's fingerprint.</summary>
    private static void SaveRaces(string directory)
    {
        // H2: the save finishing on a pool thread while the UI types. Each round the buffer is "a",
        // a save of "a" finishes on another thread while "b" is typed; "b" must stay unsaved.
        var racePath = Path.Combine(directory, "race.md");
        File.WriteAllText(racePath, "a");
        using (var manager = new DocumentManager())
        {
            var document = manager.Open(racePath);
            var fingerprint = FileFingerprint.Read(racePath);
            for (var round = 0; round < 20000; round++)
            {
                document.TextDocument.Text = "a";
                document.MarkSaved(fingerprint, "a");
                using var start = new ManualResetEventSlim();
                var save = Task.Run(() =>
                {
                    start.Wait();
                    document.MarkSaved(fingerprint, "a");
                });
                start.Set();
                document.TextDocument.Text = "b";
                save.GetAwaiter().GetResult();
                if (!document.IsModified)
                {
                    throw new InvalidOperationException($"第 {round} 輪：存檔期間打的字被標成已儲存。");
                }
            }
        }

        // A reload (B) racing a save of A finishing on a pool thread: whichever is applied last decides
        // the saved version, and "modified" must agree with it. Saved A with B in the buffer is modified;
        // saved B is not.
        var reloadRacePath = Path.Combine(directory, "reload-race.md");
        File.WriteAllText(reloadRacePath, "A");
        using (var manager = new DocumentManager())
        {
            var document = manager.Open(reloadRacePath);
            var savedA = new FileFingerprint(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            var loadedB = new FileFingerprint(1, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            for (var round = 0; round < 20000; round++)
            {
                document.ApplyLoadedContent("A", FileEncodingKind.Utf8, LineEndingKind.Lf, savedA);
                using var start = new ManualResetEventSlim();
                var save = Task.Run(() =>
                {
                    start.Wait();
                    document.MarkSaved(savedA, "A");
                });
                start.Set();
                document.ApplyLoadedContent("B", FileEncodingKind.Utf8, LineEndingKind.Lf, loadedB);
                save.GetAwaiter().GetResult();
                var expectModified = Equals(document.LastSavedFingerprint, savedA);
                if (document.IsModified != expectModified)
                {
                    throw new InvalidOperationException($"第 {round} 輪：重新載入與背景存檔交錯後，未儲存標記與已存版本不一致。");
                }
            }
        }

        // M5: quitting while a save is writing waits for it and does not throw on teardown.
        var quitPath = Path.Combine(directory, "quit.md");
        File.WriteAllText(quitPath, "x");
        var quitting = new DocumentManager();
        var quitDocument = quitting.Open(quitPath);
        quitDocument.TextDocument.Text = new string('q', 32 * 1024 * 1024);
        var writing = quitting.SaveAsync(quitDocument);
        Wait(quitting.WaitForWritesAsync(TimeSpan.FromSeconds(30)));
        quitting.Dispose();
        var quitResult = Wait(writing);
        VerificationAssert.True(quitResult.Success, $"結束時進行中的存檔應寫完、不丟例外：{quitResult.ErrorMessage}");
        VerificationAssert.Equal(32 * 1024 * 1024L, new FileInfo(quitPath).Length, "結束前進行中的存檔應完整寫入。");
        // Teardown racing an unfinished write: releasing the save gate afterwards must not throw.
        var racing = new DocumentManager();
        var racingDocument = racing.Open(quitPath);
        racingDocument.TextDocument.Text = new string('r', 32 * 1024 * 1024);
        var racingWrite = racing.SaveAsync(racingDocument);
        racing.Dispose();
        VerificationAssert.True(Wait(racingWrite).Success, "存檔途中處置 DocumentManager 不可讓存檔丟出 ObjectDisposedException。");

        // A save queued behind a slow one, no longer wanted by the time its turn comes ("don't save"),
        // writes nothing: the file keeps what the first save wrote.
        var queuedPath = Path.Combine(directory, "queued.md");
        File.WriteAllText(queuedPath, "x");
        using (var manager = new DocumentManager())
        {
            var document = manager.Open(queuedPath);
            var firstText = new string('1', 32 * 1024 * 1024);
            document.TextDocument.Text = firstText;
            var first = manager.SaveAsync(document);
            document.TextDocument.Text = "discarded edit";
            var wanted = true;
            var queued = manager.SaveAsync(document, () => Volatile.Read(ref wanted));
            Volatile.Write(ref wanted, false);
            VerificationAssert.True(Wait(first).Success, "第一次存檔應成功。");
            VerificationAssert.Equal(SaveFailureKind.Withdrawn, Wait(queued).Failure, "排隊中、已不需要的存檔應撤回。");
            VerificationAssert.Equal(firstText.Length, File.ReadAllText(queuedPath).Length, "撤回的存檔不可寫入捨棄的編輯。");
            VerificationAssert.True(document.IsModified, "撤回後文件仍是未儲存。");
        }

        // Reload: the text and the fingerprint come from one open of the file.
        var codecPath = Path.Combine(directory, "codec.md");
        File.WriteAllText(codecPath, "content");
        var decoded = new FileCodec().Read(codecPath);
        VerificationAssert.Equal(FileFingerprint.Read(codecPath), decoded.Fingerprint, "讀檔時取得的 fingerprint 應與磁碟上的相同。");
    }

    /// <summary>1-1: a plain save never writes over another program's version unless the user kept
    /// the local content for exactly that version.</summary>
    private static void ExternalChange(string directory)
    {
        var path = Path.Combine(directory, "external.md");
        File.WriteAllText(path, "original");
        using var manager = new DocumentManager();
        var document = manager.Open(path);
        document.TextDocument.Text = "local edit";

        WriteExternally(path, "other program, version A");
        var conflict = Wait(manager.SaveAsync(document));
        VerificationAssert.True(conflict.IsExternalConflict && !conflict.Success, "外部修改後一般存檔應回報外部衝突。");
        VerificationAssert.Equal("other program, version A", File.ReadAllText(path), "外部衝突時磁碟內容不可被覆寫。");
        VerificationAssert.Equal("local edit", document.Text, "外部衝突時緩衝區應維持原樣。");
        VerificationAssert.True(document.IsModified, "外部衝突時文件仍應標示未儲存。");
        VerificationAssert.True(document.LastError is null, "外部衝突不算存檔失敗，不應留下錯誤訊息。");
        VerificationAssert.True(!manager.IsSaving(document), "存檔回報衝突後不應再標成存檔中。");

        // "Keep local" for version A, but the disk moves on to version B before the save.
        document.AcceptDiskVersion(FileFingerprint.Read(path));
        WriteExternally(path, "other program, version B is longer");
        var stillConflict = Wait(manager.SaveAsync(document));
        VerificationAssert.True(stillConflict.IsExternalConflict, "同意覆寫的版本只對當時那個版本有效。");
        VerificationAssert.Equal("other program, version B is longer", File.ReadAllText(path), "磁碟換成另一個版本時不可覆寫。");

        // "Keep local" for the version now on disk lets the save through, once.
        document.AcceptDiskVersion(FileFingerprint.Read(path));
        var saved = Wait(manager.SaveAsync(document));
        VerificationAssert.True(saved.Success, "保留本機內容後一般存檔應成功。");
        VerificationAssert.Equal("local edit", File.ReadAllText(path), "保留本機內容後磁碟應是緩衝區內容。");
        VerificationAssert.True(!document.IsModified, "保留本機內容並存檔後不應再標示未儲存。");
        VerificationAssert.True(document.AcceptedDiskFingerprint is null, "存檔成功後應清掉同意覆寫的版本。");

        // A file that is gone is simply written back.
        File.Delete(path);
        document.TextDocument.Text = "written back";
        var restored = Wait(manager.SaveAsync(document));
        VerificationAssert.True(restored.Success, "檔案已不存在時一般存檔應照常寫入。");
        VerificationAssert.Equal("written back", File.ReadAllText(path), "檔案已不存在時應把內容寫回。");

        // Reloading clears an accepted version.
        WriteExternally(path, "other program, version C");
        document.AcceptDiskVersion(FileFingerprint.Read(path));
        var decoded = new FileCodec().Read(path);
        document.ApplyLoadedContent(decoded.Text, decoded.Encoding, decoded.LineEnding, decoded.Fingerprint);
        VerificationAssert.True(document.AcceptedDiskFingerprint is null, "重新載入後應清掉同意覆寫的版本。");
        VerificationAssert.Equal("other program, version C", document.Text, "重新載入後緩衝區應是磁碟版本。");

        // Save As skips the check: the save dialog already asked about replacing the file there.
        document.TextDocument.Text = "save as over a changed file";
        WriteExternally(path, "other program, version D, changed again");
        var saveAs = Wait(manager.SaveAsAsync(document, path));
        VerificationAssert.True(saveAs.Success, "另存成自己目前的路徑應照常允許，且不做外部修改檢查。");
        VerificationAssert.Equal("save as over a changed file", File.ReadAllText(path), "另存新檔應寫入緩衝區內容。");
    }

    /// <summary>1-2: Save As onto a file another open document is editing is refused without writing.</summary>
    private static void SaveAsTarget(string directory)
    {
        var pathA = Path.Combine(directory, "a.md");
        var pathB = Path.Combine(directory, "b.md");
        File.WriteAllText(pathA, "A on disk");
        File.WriteAllText(pathB, "B on disk");
        using var manager = new DocumentManager();
        var paneId = Guid.NewGuid();
        var viewA = manager.OpenView(pathA, paneId);
        var viewB = manager.OpenView(pathB, paneId);
        viewA.Document.TextDocument.Text = "A buffer";
        viewB.Document.TextDocument.Text = "B buffer";

        var refused = Wait(manager.SaveAsAsync(viewA.Document, pathB.ToUpperInvariant()));
        VerificationAssert.Equal(SaveFailureKind.TargetOpenElsewhere, refused.Failure, "另存到另一份開著的文件路徑應被拒絕（不分大小寫）。");
        VerificationAssert.Equal("B on disk", File.ReadAllText(pathB), "被拒絕的另存新檔不可寫入目標檔案。");
        VerificationAssert.Equal("A on disk", File.ReadAllText(pathA), "被拒絕的另存新檔不可動到原檔。");
        VerificationAssert.Equal(pathA, viewA.Document.FilePath, "被拒絕的另存新檔，文件應留在原路徑。");
        VerificationAssert.Equal("A buffer", viewA.Document.Text, "被拒絕的另存新檔，緩衝區應維持原樣。");
        VerificationAssert.Equal("B buffer", viewB.Document.Text, "另一份文件的緩衝區應維持原樣。");
        VerificationAssert.True(ReferenceEquals(viewB.Document, manager.FindDocument(pathB)), "路徑對照仍應指向原本的文件。");

        // Two documents saved as the same new file at once: only one gets it.
        var target = Path.Combine(directory, "both.md");
        var first = manager.SaveAsAsync(viewA.Document, target);
        var second = manager.SaveAsAsync(viewB.Document, target);
        var results = Task.WhenAll(first, second).GetAwaiter().GetResult();
        VerificationAssert.Equal(1, results.Count(result => result.Success), "兩份文件同時另存到同一個新檔，只能有一份成功。");
        var winner = results[0].Success ? viewA : viewB;
        var loser = results[0].Success ? viewB : viewA;
        VerificationAssert.Equal(winner.Document.Text, File.ReadAllText(target), "新檔內容應是成功那份文件的緩衝區。");
        VerificationAssert.True(loser.Document.FilePath != Path.GetFullPath(target), "失敗的那份文件不可指向新檔。");

        // Closing the loser must not drop the winner's path entry.
        manager.CloseView(loser.ViewId);
        VerificationAssert.True(ReferenceEquals(winner.Document, manager.FindDocument(target)), "關閉另一份文件不可移除新檔的路徑對照。");

        // The last tab closed while its Save As is still writing: the closed document must not be put
        // back in the table under either path, so both can be opened again as fresh documents.
        var closingSource = Path.Combine(directory, "closing.md");
        var closingTarget = Path.Combine(directory, "closing-saved.md");
        File.WriteAllText(closingSource, "on disk");
        var closingView = manager.OpenView(closingSource, paneId);
        closingView.Document.TextDocument.Text = new string('x', 64 * 1024 * 1024);
        var closingDocument = closingView.Document;
        VerificationAssert.True(!manager.IsSaving(closingDocument), "尚未存檔時不應標成存檔中。");
        var saving = manager.SaveAsAsync(closingDocument, closingTarget);
        // The external-change check skips a document while this is true (the path is half switched).
        ExpectSavingWhileRunning(manager, closingDocument, saving, "另存新檔");
        if (saving.IsCompleted)
        {
            Console.WriteLine("[Audit] 略過「另存途中關閉分頁」：寫入已完成，無法在途中關閉。");
        }
        else
        {
            manager.CloseView(closingView.ViewId);
            VerificationAssert.True(Wait(saving).Success, "途中關閉分頁，已開始的另存新檔仍應寫完。");
            VerificationAssert.True(!manager.IsSaving(closingDocument), "另存新檔完成後不應再標成存檔中。");
            VerificationAssert.True(manager.FindDocument(closingTarget) is null, "已關閉的文件不可被登記回新路徑。");
            VerificationAssert.True(manager.FindDocument(closingSource) is null, "已關閉的文件不可留在舊路徑。");
            var reopened = manager.OpenView(closingTarget, paneId);
            VerificationAssert.True(!ReferenceEquals(reopened.Document, closingDocument), "重新開啟新檔應是新的文件，不是已關閉的那份。");
            manager.CloseView(reopened.ViewId);
        }
    }

    /// <summary>1-3: a .gss beside the document is read, written, hidden, moved or deleted only when it
    /// is a snapshot history this build understands.</summary>
    private static void SnapshotSidecarKinds(string directory)
    {
        var snapshots = new SnapshotService();
        const string settingsJson = "{\n  \"kind\": \"glystrata-settings\",\n  \"language\": \"en\"\n}";
        const string tooNewJson = "{\n  \"schemaVersion\": 2,\n  \"sourcePath\": \"x\",\n  \"snapshots\": []\n}";
        const string noSnapshotsJson = "{\n  \"schemaVersion\": 1,\n  \"sourcePath\": \"x\"\n}";

        ExpectLeftAlone(snapshots, directory, "settings.md", settingsJson, SnapshotSidecarProblem.NotSnapshotSidecar, deletable: false);
        ExpectLeftAlone(snapshots, directory, "newer.md", tooNewJson, SnapshotSidecarProblem.TooNew, deletable: false);
        ExpectLeftAlone(snapshots, directory, "nosnapshots.md", noSnapshotsJson, SnapshotSidecarProblem.Corrupt, deletable: true);
        ExpectLeftAlone(snapshots, directory, "broken.md", "{ not json", SnapshotSidecarProblem.Corrupt, deletable: true);

        // Settings exported beside a document are not hidden and do not follow a rename.
        var source = Path.Combine(directory, "hide.md");
        File.WriteAllText(source, "text");
        var sidecar = SnapshotSidecarStore.GetSidecarPath(source);
        File.WriteAllText(sidecar, settingsJson);
        SnapshotSidecarStore.ApplyVisibility(source, hidden: true);
        VerificationAssert.True(!File.GetAttributes(sidecar).HasFlag(FileAttributes.Hidden), "匯出的設定檔不可被設成隱藏。");
        var renamed = Path.Combine(directory, "hide-renamed.md");
        SnapshotSidecarStore.RenameSidecar(source, renamed);
        VerificationAssert.True(File.Exists(sidecar) && !File.Exists(SnapshotSidecarStore.GetSidecarPath(renamed)), "文件改名時匯出的設定檔不可跟著搬。");

        // A real sidecar from an older build (no notice, minimal fields) still works.
        var oldSource = Path.Combine(directory, "old.md");
        File.WriteAllText(oldSource, "current text");
        File.WriteAllText(SnapshotSidecarStore.GetSidecarPath(oldSource),
            "{\"schemaVersion\":1,\"sourcePath\":\"x\",\"snapshots\":[{\"id\":\"8f0c3f0e-1b3e-4c55-9d4f-0a5a2b6c7d8e\",\"createdUtc\":\"2026-01-01T00:00:00Z\",\"text\":\"old\",\"encoding\":0,\"lineEnding\":1}]}");
        VerificationAssert.Equal(1, Wait(snapshots.ListAsync(oldSource)).Count, "舊版快照檔應照常讀取。");

        // A file whose contents cannot be read might be a settings export: deleting all refuses and keeps it.
        // FileShare.Delete without Read: reading fails while deleting would still go through.
        var lockedSource = Path.Combine(directory, "locked.md");
        File.WriteAllText(lockedSource, "text");
        var lockedSidecar = SnapshotSidecarStore.GetSidecarPath(lockedSource);
        File.WriteAllText(lockedSidecar, settingsJson);
        using (new FileStream(lockedSidecar, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            ExpectIOException(() => snapshots.DeleteAllAsync(lockedSource), "讀不到內容的 .gss，刪除全部");
            VerificationAssert.True(File.Exists(lockedSidecar), "讀不到內容的 .gss，刪除全部不可刪檔。");
        }
        VerificationAssert.Equal(settingsJson, File.ReadAllText(lockedSidecar), "讀不到內容的 .gss，刪除全部後必須完全不動。");

        // Creating a snapshot over a sidecar that cannot be read refuses too, leaving bytes and time alone.
        // The content is a valid history, so only the failed read can stop the write.
        File.WriteAllText(lockedSidecar, "{\"schemaVersion\":1,\"sourcePath\":\"x\",\"snapshots\":[]}");
        var lockedBytes = File.ReadAllBytes(lockedSidecar);
        var lockedTime = File.GetLastWriteTimeUtc(lockedSidecar);
        using (var lockedDocument = new DocumentManager().Open(lockedSource))
        {
            lockedDocument.TextDocument.Text = "edited";
            using (new FileStream(lockedSidecar, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                ExpectIOException(() => snapshots.CreateAsync(lockedDocument, 20), "讀不到內容的 .gss，建立快照");
                // The store's own write, which does not read first: only its guard can stop it.
                var entry = new SnapshotInfo(Guid.NewGuid(), DateTime.UtcNow, "x", FileEncodingKind.Utf8, LineEndingKind.Lf, null);
                ExpectIOException(() => new SnapshotSidecarStore().WriteAsync(lockedSource, [entry]), "讀不到內容的 .gss，直接寫入");
            }
            VerificationAssert.Equal("edited", lockedDocument.Text, "寫入快照被拒不可動到緩衝區。");
        }
        VerificationAssert.True(lockedBytes.SequenceEqual(File.ReadAllBytes(lockedSidecar)), "讀不到內容的 .gss，寫入被拒後位元組必須不變。");
        VerificationAssert.Equal(lockedTime, File.GetLastWriteTimeUtc(lockedSidecar), "讀不到內容的 .gss，寫入被拒後修改時間必須不變。");

        // "Kind" in any case marks a settings file too, with or without a snapshots array.
        ExpectLeftAlone(snapshots, directory, "kindcase.md", "{\"Kind\":\"glystrata-settings\",\"language\":0}",
            SnapshotSidecarProblem.NotSnapshotSidecar, deletable: false);
        // A settings file is told apart by "kind" wherever it sits, even after a newer schemaVersion.
        ExpectLeftAlone(snapshots, directory, "kindlast.md", "{\"schemaVersion\":2,\"snapshots\":[],\"kind\":\"glystrata-settings\"}",
            SnapshotSidecarProblem.NotSnapshotSidecar, deletable: false);
        // Entries without an id or time are damaged; null text and note read as empty instead of crashing.
        ExpectLeftAlone(snapshots, directory, "noid.md", "{\"schemaVersion\":1,\"snapshots\":[{\"text\":\"a\"}]}",
            SnapshotSidecarProblem.Corrupt, deletable: true);
        var nullSource = Path.Combine(directory, "nulltext.md");
        File.WriteAllText(nullSource, "text");
        File.WriteAllText(SnapshotSidecarStore.GetSidecarPath(nullSource),
            "{\"schemaVersion\":1,\"snapshots\":[{\"id\":\"8f0c3f0e-1b3e-4c55-9d4f-0a5a2b6c7d8e\",\"createdUtc\":\"2026-01-01T00:00:00Z\",\"text\":null,\"note\":null}]}");
        var nullEntry = Wait(snapshots.ListAsync(nullSource)).Single();
        VerificationAssert.True(nullEntry.Text == string.Empty && nullEntry.Note == string.Empty, "text／note 為 null 時應讀成空字串。");

        // A .gss that cannot be read is neither hidden nor moved: it may be a settings export.
        var unreadableSource = Path.Combine(directory, "unreadable.md");
        File.WriteAllText(unreadableSource, "text");
        var unreadableSidecar = SnapshotSidecarStore.GetSidecarPath(unreadableSource);
        File.WriteAllText(unreadableSidecar, settingsJson);
        var unreadableRenamed = Path.Combine(directory, "unreadable-renamed.md");
        using (new FileStream(unreadableSidecar, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            SnapshotSidecarStore.ApplyVisibility(unreadableSource, hidden: true);
            SnapshotSidecarStore.RenameSidecar(unreadableSource, unreadableRenamed);
        }
        VerificationAssert.True(File.Exists(unreadableSidecar) && !File.Exists(SnapshotSidecarStore.GetSidecarPath(unreadableRenamed)), "讀不到內容的 .gss，文件改名時不可搬走。");
        VerificationAssert.True(!File.GetAttributes(unreadableSidecar).HasFlag(FileAttributes.Hidden), "讀不到內容的 .gss 不可被設成隱藏。");
        VerificationAssert.Equal(settingsJson, File.ReadAllText(unreadableSidecar), "讀不到內容的 .gss 必須完全不動。");

        MacInterop(snapshots, directory);
    }

    /// <summary>Section 4 of the plan, Windows half: a .gss the Mac build wrote is still a snapshot file
    /// here, and a settings file the Mac build exported is refused as one.</summary>
    private static void MacInterop(SnapshotService snapshots, string directory)
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "Glystrata.sln")))
        {
            repo = repo.Parent;
        }
        VerificationAssert.True(repo is not null, "找不到 repo 根目錄，無法讀 Mac 寫出的快照範例。");
        var samples = Path.Combine(repo!.FullName, "docs", "reference", "mac-snapshots");
        var macDirectory = Path.Combine(directory, "mac");
        Directory.CreateDirectory(macDirectory);
        var source = Path.Combine(macDirectory, "筆記.md");
        File.Copy(Path.Combine(samples, "筆記.md"), source);
        File.Copy(Path.Combine(samples, "筆記.md.gss"), SnapshotSidecarStore.GetSidecarPath(source));

        var fromMac = Wait(snapshots.ListAsync(source));
        VerificationAssert.Equal(3, fromMac.Count, "Mac 寫出的快照檔應讀得到三筆。");
        VerificationAssert.True(fromMac.Any(snapshot => snapshot.Note.Length > 0), "Mac 寫的備註應保留。");
        using (var document = new DocumentManager().Open(source))
        {
            document.TextDocument.Text += "\nWindows 加的一行";
            VerificationAssert.True(Wait(snapshots.CreateAsync(document, 20)) is not null, "Windows 應能在 Mac 寫出的快照檔上新增快照。");
        }
        VerificationAssert.Equal(4, Wait(snapshots.ListAsync(source)).Count, "Windows 寫回後應有四筆。");

        // What the Mac build's settings export looks like (Swift JSONEncoder: sorted keys, " : ").
        var settingsSource = Path.Combine(macDirectory, "settings-beside.md");
        File.WriteAllText(settingsSource, "text");
        const string macSettings = "{\n  \"kind\" : \"glystrata-settings\",\n  \"language\" : \"zh-Hant\",\n  \"snapshotIntervalMinutes\" : 10\n}";
        File.WriteAllText(SnapshotSidecarStore.GetSidecarPath(settingsSource), macSettings);
        ExpectProblem(() => snapshots.ListAsync(settingsSource), SnapshotSidecarProblem.NotSnapshotSidecar, "Mac 匯出的設定檔");
        VerificationAssert.Equal(macSettings, File.ReadAllText(SnapshotSidecarStore.GetSidecarPath(settingsSource)), "Mac 匯出的設定檔必須完全不動。");

        // The final Mac build's own files (docs/reference/mac-snapshots, PR #13).
        var finalSource = Path.Combine(macDirectory, "筆記-最終版.md");
        File.Copy(Path.Combine(samples, "筆記-最終版.md"), finalSource);
        File.Copy(Path.Combine(samples, "筆記-最終版.md.gss"), SnapshotSidecarStore.GetSidecarPath(finalSource));
        var finalFromMac = Wait(snapshots.ListAsync(finalSource));
        VerificationAssert.Equal(3, finalFromMac.Count, "Mac 最終版寫出的快照檔應讀得到三筆。");
        VerificationAssert.True(finalFromMac[1].Note.Length > 0, "Mac 最終版樣本的第二筆應有備註。");
        VerificationAssert.Equal(1, finalFromMac.Count(snapshot => snapshot.Note.Length > 0), "Mac 最終版樣本只有第二筆有備註。");
        using (var document = new DocumentManager().Open(finalSource))
        {
            document.TextDocument.Text += "\nWindows 最終版加的一行";
            VerificationAssert.True(Wait(snapshots.CreateAsync(document, 20)) is not null, "Windows 應能在 Mac 最終版的快照檔上新增快照。");
        }
        var finalAfter = Wait(snapshots.ListAsync(finalSource));
        VerificationAssert.Equal(4, finalAfter.Count, "Windows 寫回 Mac 最終版快照檔後應有四筆。");
        VerificationAssert.True(finalFromMac.All(old => finalAfter.Any(snapshot => snapshot.Id == old.Id && snapshot.Note == old.Note && snapshot.Text == old.Text)),
            "Windows 寫回後，Mac 原有的三筆（含備註）應完整保留。");

        // The settings file the final Mac build exports, placed where a document's history would be.
        var exported = File.ReadAllBytes(Path.Combine(samples, "glystrata-settings.gss"));
        var exportedSource = Path.Combine(macDirectory, "設定旁邊.md");
        File.WriteAllText(exportedSource, "text");
        var exportedSidecar = SnapshotSidecarStore.GetSidecarPath(exportedSource);
        File.WriteAllBytes(exportedSidecar, exported);
        using (var document = new DocumentManager().Open(exportedSource))
        {
            document.TextDocument.Text = "edited";
            ExpectProblem(() => snapshots.ListAsync(exportedSource), SnapshotSidecarProblem.NotSnapshotSidecar, "Mac 最終版匯出的設定檔：讀取快照");
            ExpectProblem(() => snapshots.CreateAsync(document, 20), SnapshotSidecarProblem.NotSnapshotSidecar, "Mac 最終版匯出的設定檔：建立快照");
            ExpectProblem(() => snapshots.DeleteAllAsync(exportedSource), SnapshotSidecarProblem.NotSnapshotSidecar, "Mac 最終版匯出的設定檔：刪除全部");
        }
        VerificationAssert.True(exported.SequenceEqual(File.ReadAllBytes(exportedSidecar)), "Mac 最終版匯出的設定檔必須完全不動。");
    }

    private static void ExpectLeftAlone(
        SnapshotService snapshots, string directory, string name, string content, SnapshotSidecarProblem problem, bool deletable)
    {
        var source = Path.Combine(directory, name);
        File.WriteAllText(source, $"text of {name}");
        var sidecar = SnapshotSidecarStore.GetSidecarPath(source);
        File.WriteAllText(sidecar, content);
        using var document = new DocumentManager().Open(source);
        document.TextDocument.Text = $"edited {name}";

        ExpectProblem(() => snapshots.ListAsync(source), problem, $"{name}：讀取快照");
        ExpectProblem(() => snapshots.CreateAsync(document, 20), problem, $"{name}：建立快照");
        VerificationAssert.Equal(content, File.ReadAllText(sidecar), $"{name}：讀取或建立快照失敗後 .gss 必須完全不動。");
        VerificationAssert.Equal($"edited {name}", document.Text, $"{name}：快照失敗不可動到緩衝區。");

        if (deletable)
        {
            Wait(snapshots.DeleteAllAsync(source));
            VerificationAssert.True(!File.Exists(sidecar), $"{name}：損壞的快照檔應允許刪除。");
        }
        else
        {
            ExpectProblem(() => snapshots.DeleteAllAsync(source), problem, $"{name}：刪除全部");
            VerificationAssert.Equal(content, File.ReadAllText(sidecar), $"{name}：刪除全部被拒後 .gss 必須完全不動。");
        }
    }

    /// <summary>
    /// IsSaving is set before the save's first await and cleared in its finally, just before the task
    /// completes. So it is read first: if it is false, the task must be finished, or finish within a
    /// moment (the few instructions between the finally and completion). A save still running well
    /// after that was never marked. The 64 MB text makes the write take far longer than the margin.
    /// </summary>
    private static void ExpectSavingWhileRunning(DocumentManager manager, DocumentSession document, Task task, string label)
    {
        if (manager.IsSaving(document))
        {
            return;
        }

        VerificationAssert.True(task.IsCompleted || task.Wait(TimeSpan.FromMilliseconds(50)), $"{label}寫入期間應標成存檔中。");
    }

    private static void ExpectIOException(Func<Task> action, string label)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (IOException exception) when (exception is not SnapshotSidecarException)
        {
            return;
        }

        throw new InvalidOperationException($"{label}應丟出 IOException。");
    }

    private static void ExpectProblem(Func<Task> action, SnapshotSidecarProblem expected, string label)
    {
        try
        {
            action().GetAwaiter().GetResult();
        }
        catch (SnapshotSidecarException exception)
        {
            VerificationAssert.Equal(expected, exception.Problem, $"{label}的錯誤種類不對。");
            return;
        }

        throw new InvalidOperationException($"{label}應丟出 {expected}。");
    }

    // Console Main has no synchronization context; blocking keeps every TextDocument access on this thread.
    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static void Wait(Task task) => task.GetAwaiter().GetResult();

    /// <summary>Writes as another program would, making sure the fingerprint (length and time) changes.</summary>
    private static void WriteExternally(string path, string text)
    {
        var before = FileFingerprint.Read(path);
        File.WriteAllText(path, text);
        if (Equals(FileFingerprint.Read(path), before))
        {
            File.SetLastWriteTimeUtc(path, before.LastWriteTimeUtc.AddSeconds(2));
        }
    }
}
