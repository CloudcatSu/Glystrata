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
        if (saving.IsCompleted)
        {
            Console.WriteLine("[Audit] 略過「另存途中關閉分頁」：寫入同步完成，無法在途中關閉。");
        }
        else
        {
            // The external-change check skips a document while this is true (the path is half switched).
            VerificationAssert.True(manager.IsSaving(closingDocument), "另存新檔寫入期間應標成存檔中。");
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
