namespace Glystrata.Core.Documents;

public sealed class DocumentManager : IDisposable
{
    private readonly Dictionary<string, DocumentSession> _documents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, DocumentViewState> _views = new();
    private readonly Dictionary<Guid, SemaphoreSlim> _saveGates = new();
    // Save As targets being written right now (canonical path → document), so two documents cannot
    // both be moved onto the same file while the first write is still under way.
    private readonly Dictionary<string, Guid> _saveAsTargets = new(StringComparer.OrdinalIgnoreCase);
    // Saves under way per document (a save and a Save As can overlap), so the external-change check
    // can tell the app's own write, or a path that is being switched, from another program's change.
    private readonly Dictionary<Guid, int> _savesInFlight = new();
    private readonly FileCodec _codec;
    private readonly FilePersistenceService _persistence;
    private bool _disposed;
    private int _writesInFlight;

    public DocumentManager(FileCodec? codec = null, FilePersistenceService? persistence = null)
    {
        _codec = codec ?? new FileCodec();
        _persistence = persistence ?? new FilePersistenceService(_codec);
    }

    public IReadOnlyCollection<DocumentSession> Documents => _documents.Values;

    public IReadOnlyCollection<DocumentViewState> Views => _views.Values;

    public DocumentSession Open(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var key = CanonicalizePath(fullPath);
        if (_documents.TryGetValue(key, out var existing))
        {
            return existing;
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("找不到指定檔案。", fullPath);
        }

        var decoded = _codec.Read(fullPath);
        var document = new DocumentSession(fullPath, decoded.Text, decoded.Encoding, decoded.LineEnding, decoded.Fingerprint);
        _documents[key] = document;
        return document;
    }

    public DocumentViewState OpenView(string path, Guid paneId, Guid? sourceGroupId = null, bool newView = false)
    {
        var document = Open(path);
        var existingView = !newView
            ? _views.Values.FirstOrDefault(view => string.Equals(view.Document.DocumentKey, document.DocumentKey, StringComparison.OrdinalIgnoreCase))
            : null;
        if (existingView is not null)
        {
            existingView.SourceGroupId = sourceGroupId ?? existingView.SourceGroupId;
            return existingView;
        }

        return CreateView(document, sourceGroupId, paneId);
    }

    public DocumentViewState CreateUntitled(Guid paneId, Guid? sourceGroupId = null)
    {
        var document = new DocumentSession(null, string.Empty, FileEncodingKind.Utf8, LineEndingKind.Lf);
        _documents[document.DocumentKey] = document;
        return CreateView(document, sourceGroupId, paneId);
    }

    public DocumentViewState CreateView(DocumentSession document, Guid? sourceGroupId, Guid paneId)
    {
        ArgumentNullException.ThrowIfNull(document);
        var nextOrder = _views.Values.Where(candidate => candidate.PaneId == paneId)
            .Select(candidate => candidate.TabOrder)
            .DefaultIfEmpty(-1)
            .Max() + 1;
        var view = new DocumentViewState(document, sourceGroupId, paneId) { TabOrder = nextOrder };
        _views[view.ViewId] = view;
        return view;
    }

    /// <summary>Applies a new tab order within a pane after a drag-drop reorder.</summary>
    public void ReorderViews(Guid paneId, IReadOnlyList<Guid> orderedViewIds)
    {
        for (var index = 0; index < orderedViewIds.Count; index++)
        {
            if (_views.TryGetValue(orderedViewIds[index], out var view) && view.PaneId == paneId)
            {
                view.TabOrder = index;
            }
        }
    }

    public void CloseView(Guid viewId)
    {
        if (!_views.Remove(viewId, out var view))
        {
            return;
        }

        if (_views.Values.All(candidate => !ReferenceEquals(candidate.Document, view.Document)))
        {
            // Only if the key still points at this document: another one may own the path by now.
            if (_documents.TryGetValue(view.Document.DocumentKey, out var owner) && ReferenceEquals(owner, view.Document))
            {
                _documents.Remove(view.Document.DocumentKey);
            }
            view.Document.Dispose();
        }
    }

    /// <summary>
    /// A plain save looks at the file once more right before writing and writes nothing if another
    /// program has changed it since, unless the user agreed to replace that exact version
    /// (<see cref="SaveResult.ExternalConflict"/>). A file that is gone is written back as usual.
    /// </summary>
    /// <param name="stillWanted">Asked once the save's turn comes, before the text is taken: a save
    /// queued behind another one may no longer be wanted by then (the user chose not to save). It runs
    /// on a pool thread, so it may only read thread-safe state. False → <see cref="SaveResult.Withdrawn"/>.</param>
    public async Task<SaveResult> SaveAsync(DocumentSession document, Func<bool>? stillWanted = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        BeginSave(document);
        try
        {
            return await SaveCoreAsync(document, checkDisk: true, cancellationToken, stillWanted).ConfigureAwait(false);
        }
        finally
        {
            EndSave(document);
        }
    }

    /// <summary>Whether a save or Save As of <paramref name="document"/> has started and not finished.</summary>
    public bool IsSaving(DocumentSession document)
    {
        lock (_savesInFlight)
        {
            return _savesInFlight.ContainsKey(document.SessionId);
        }
    }

    private void BeginSave(DocumentSession document)
    {
        lock (_savesInFlight)
        {
            _savesInFlight[document.SessionId] = _savesInFlight.GetValueOrDefault(document.SessionId) + 1;
        }
    }

    private void EndSave(DocumentSession document)
    {
        lock (_savesInFlight)
        {
            var count = _savesInFlight.GetValueOrDefault(document.SessionId);
            if (count > 1)
            {
                _savesInFlight[document.SessionId] = count - 1;
            }
            else
            {
                _savesInFlight.Remove(document.SessionId);
            }
        }
    }

    private async Task<SaveResult> SaveCoreAsync(DocumentSession document, bool checkDisk, CancellationToken cancellationToken, Func<bool>? stillWanted = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.FilePath is null)
        {
            return SaveResult.Failed("未命名文件必須先另存新檔。");
        }

        var gate = GetSaveGate(document.SessionId);
        var entered = false;
        Interlocked.Increment(ref _writesInFlight);
        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (stillWanted is not null && !stillWanted())
            {
                return SaveResult.Withdrawn;
            }
            if (checkDisk && document.FilePath is { } path && File.Exists(path) &&
                !document.MayOverwrite(FileFingerprint.Read(path)))
            {
                return SaveResult.ExternalConflict;
            }

            var text = document.Text;
            var fingerprint = await _persistence.SaveAsync(document, text, cancellationToken).ConfigureAwait(false);
            document.MarkSaved(fingerprint, text);
            return SaveResult.Succeeded(fingerprint);
        }
        catch (Exception exception)
        {
            var message = $"儲存失敗：{exception.Message}";
            document.SetSaveError(message);
            return SaveResult.Failed(message);
        }
        finally
        {
            if (entered)
            {
                gate.Release();
            }
            Interlocked.Decrement(ref _writesInFlight);
        }
    }

    /// <summary>
    /// Waits, up to <paramref name="timeout"/>, until no file write is under way. Quitting calls this
    /// before tearing down, so a save already started (an auto-save, a Save As) finishes its write.
    /// Only the write itself is waited for, not what the UI does after it, which needs the UI thread.
    /// </summary>
    public async Task WaitForWritesAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _writesInFlight) > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Refused without writing when another open document already has <paramref name="path"/>, or is
    /// being saved there right now: the two buffers would take turns overwriting the same file. Skips
    /// the external-change check, since the save dialog already asked about replacing the file.
    /// </summary>
    public async Task<SaveResult> SaveAsAsync(DocumentSession document, string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var targetKey = CanonicalizePath(path);
        lock (_saveAsTargets)
        {
            if ((_documents.TryGetValue(targetKey, out var owner) && !ReferenceEquals(owner, document)) ||
                (_saveAsTargets.TryGetValue(targetKey, out var writer) && writer != document.SessionId))
            {
                return SaveResult.TargetOpenElsewhere;
            }
            _saveAsTargets[targetKey] = document.SessionId;
        }

        BeginSave(document);
        try
        {
            return await SaveAsCoreAsync(document, path, targetKey, cancellationToken);
        }
        finally
        {
            EndSave(document);
            lock (_saveAsTargets)
            {
                _saveAsTargets.Remove(targetKey);
            }
        }
    }

    private async Task<SaveResult> SaveAsCoreAsync(DocumentSession document, string path, string targetKey, CancellationToken cancellationToken)
    {
        var oldPath = document.FilePath;
        var oldKey = document.DocumentKey;
        document.SetFilePath(path);
        var result = await SaveCoreAsync(document, checkDisk: false, cancellationToken);
        if (result.Success)
        {
            if (_documents.TryGetValue(oldKey, out var oldOwner) && ReferenceEquals(oldOwner, document))
            {
                _documents.Remove(oldKey);
            }
            // Its last tab may have been closed while the file was written: a closed document must not
            // come back into the table and block the path for the next one opened there.
            if (_views.Values.Any(view => ReferenceEquals(view.Document, document)))
            {
                _documents[targetKey] = document;
            }
        }
        else if (string.Equals(document.FilePath, path, StringComparison.Ordinal))
        {
            if (oldPath is not null)
            {
                document.SetFilePath(oldPath);
            }
            else
            {
                document.ClearFilePath();
            }
        }

        // Closing the last tab mid-write looked the document up under the path being written, so its
        // old entry is still here; drop it now that nothing can use it.
        if (!_views.Values.Any(view => ReferenceEquals(view.Document, document)) &&
            _documents.TryGetValue(oldKey, out var closedOwner) && ReferenceEquals(closedOwner, document))
        {
            _documents.Remove(oldKey);
        }

        return result;
    }

    /// <summary>Repoints a document at a path whose file was already moved on disk (e.g. a rename), without re-saving its content.</summary>
    public void RenamePath(DocumentSession document, string newPath)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPath);

        var oldKey = document.DocumentKey;
        document.SetFilePath(newPath);
        _documents.Remove(oldKey);
        _documents[document.DocumentKey] = document;
    }

    public DocumentViewState? FindView(Guid viewId) => _views.GetValueOrDefault(viewId);

    public DocumentSession? FindDocument(string path) => _documents.GetValueOrDefault(CanonicalizePath(path));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var document in _documents.Values)
        {
            document.Dispose();
        }

        // The save gates are not disposed: a write still finishing would release one after this and
        // throw. They hold no wait handle (AvailableWaitHandle is never used), so dropping them is enough.
        _documents.Clear();
        _views.Clear();
        lock (_saveGates)
        {
            _saveGates.Clear();
        }
    }

    public static string CanonicalizePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath);
        if (!string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase))
        {
            fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return fullPath.ToUpperInvariant();
    }

    private SemaphoreSlim GetSaveGate(Guid sessionId)
    {
        lock (_saveGates)
        {
            if (!_saveGates.TryGetValue(sessionId, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _saveGates[sessionId] = gate;
            }

            return gate;
        }
    }
}
