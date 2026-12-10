using ICSharpCode.AvalonEdit.Document;

namespace Glystrata.Core.Documents;

public enum FileEncodingKind
{
    Utf8,
    Utf8WithBom,
    Utf16LittleEndian
}

public enum LineEndingKind
{
    CrLf,
    Lf,
    Cr
}

public sealed record FileFingerprint(long Length, DateTime LastWriteTimeUtc)
{
    public static FileFingerprint Read(string path)
    {
        var info = new FileInfo(path);
        return new FileFingerprint(info.Length, info.LastWriteTimeUtc);
    }
}

public sealed record DecodedText(
    string Text,
    FileEncodingKind Encoding,
    LineEndingKind LineEnding,
    FileFingerprint Fingerprint);

public enum SaveFailureKind
{
    None,
    Error,
    /// <summary>Nothing was written: another program changed the file and the user has not agreed to
    /// replace that version. Not an error; the caller asks the user.</summary>
    ExternalConflict,
    /// <summary>Save As onto a file that another open document is editing (or is being saved to).</summary>
    TargetOpenElsewhere,
    /// <summary>Nothing was written: by the time the save's turn came, it was no longer wanted (the user
    /// chose not to save the document). Not an error.</summary>
    Withdrawn
}

public sealed record SaveResult(bool Success, string? ErrorMessage, FileFingerprint? Fingerprint, SaveFailureKind Failure = SaveFailureKind.None)
{
    public bool IsExternalConflict => Failure == SaveFailureKind.ExternalConflict;

    public static SaveResult Failed(string message) => new(false, message, null, SaveFailureKind.Error);

    public static SaveResult Succeeded(FileFingerprint fingerprint) => new(true, null, fingerprint);

    public static SaveResult ExternalConflict { get; } = new(false, null, null, SaveFailureKind.ExternalConflict);

    public static SaveResult TargetOpenElsewhere { get; } = new(false, null, null, SaveFailureKind.TargetOpenElsewhere);

    public static SaveResult Withdrawn { get; } = new(false, null, null, SaveFailureKind.Withdrawn);
}

public sealed class DocumentSession : IDisposable, INotifyPropertyChanged
{
    private bool _isModified;
    private bool _suppressTextChange;
    private bool _disposed;
    private string? _filePath;
    private string _documentKey;
    private string _text;
    private FileFingerprint? _lastSavedFingerprint;
    private string _lastSavedText;
    private string? _lastError;
    // A save finishes on a pool thread while typing goes on on the UI thread. Each side updates its
    // half (the saved text, or the buffer text) and recomputes "modified" under this lock, so the
    // later of the two always sees both and a keystroke made during a save cannot be marked saved.
    private readonly object _modifiedLock = new();

    public DocumentSession(
        string? filePath,
        string text,
        FileEncodingKind encoding,
        LineEndingKind lineEnding,
        FileFingerprint? fingerprint = null)
    {
        SessionId = Guid.NewGuid();
        _filePath = filePath is null ? null : Path.GetFullPath(filePath);
        _documentKey = _filePath is null ? $"untitled:{SessionId:N}" : DocumentManager.CanonicalizePath(_filePath);
        TextDocument = new TextDocument(text);
        _text = text;
        TextDocument.UndoStack.ClearAll();
        TextDocument.UndoStack.MarkAsOriginalFile();
        TextDocument.TextChanged += OnTextChanged;
        Encoding = encoding;
        LineEnding = lineEnding;
        _lastSavedFingerprint = fingerprint;
        _lastSavedText = text;
    }

    public Guid SessionId { get; }

    public string? FilePath => _filePath;

    public string DocumentKey => _documentKey;

    public TextDocument TextDocument { get; }

    public string Text => Volatile.Read(ref _text);

    public FileEncodingKind Encoding { get; private set; }

    public LineEndingKind LineEnding { get; private set; }

    public bool IsUntitled => _filePath is null;

    public bool IsModified
    {
        get => _isModified;
        private set
        {
            if (_isModified == value)
            {
                return;
            }

            _isModified = value;
            OnPropertyChanged(nameof(IsModified));
        }
    }

    public FileFingerprint? LastSavedFingerprint => _lastSavedFingerprint;

    /// <summary>A version of the file written by another program that the user chose to replace with
    /// this buffer ("keep local"). A plain save may write over exactly this version and no other.</summary>
    public FileFingerprint? AcceptedDiskFingerprint { get; private set; }

    /// <summary>Records the user's "keep local" answer for the version of the file now on disk.</summary>
    public void AcceptDiskVersion(FileFingerprint fingerprint) => AcceptedDiskFingerprint = fingerprint;

    /// <summary>Whether a plain save may write over a file whose current fingerprint is
    /// <paramref name="onDisk"/>: the version this buffer last read or wrote, or one the user agreed to replace.</summary>
    public bool MayOverwrite(FileFingerprint onDisk) =>
        Equals(onDisk, _lastSavedFingerprint) || Equals(onDisk, AcceptedDiskFingerprint);

    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (string.Equals(_lastError, value, StringComparison.Ordinal))
            {
                return;
            }

            _lastError = value;
            OnPropertyChanged(nameof(LastError));
        }
    }

    public DateTime? LastSnapshotUtc { get; set; }

    public string? LastSnapshotText { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? TextChanged;

    public void ApplyLoadedContent(
        string text,
        FileEncodingKind encoding,
        LineEndingKind lineEnding,
        FileFingerprint? fingerprint)
    {
        ReplaceBuffer(text);
        TextDocument.UndoStack.MarkAsOriginalFile();

        Encoding = encoding;
        LineEnding = lineEnding;
        // Under the same lock as a save finishing on a pool thread, so the saved text, its fingerprint
        // and "modified" always come from whichever of the two was applied last.
        RefreshModified(() =>
        {
            _lastSavedFingerprint = fingerprint;
            AcceptedDiskFingerprint = null;
            _lastSavedText = text;
            Volatile.Write(ref _text, text);
        });
        LastError = null;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Encoding));
        OnPropertyChanged(nameof(LineEnding));
    }

    public void ApplyRestoredContent(string text, FileEncodingKind encoding, LineEndingKind lineEnding)
    {
        ReplaceBuffer(text);
        Encoding = encoding;
        LineEnding = lineEnding;
        // A restored version counts as an edit even when it matches what is saved.
        RefreshModified(() => Volatile.Write(ref _text, text), forceModified: true);
        LastError = null;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Encoding));
        OnPropertyChanged(nameof(LineEnding));
    }

    /// <param name="savedText">What was actually written. A save runs off the UI thread, so the buffer
    /// may have moved on by the time it finishes; anything typed meanwhile is still unsaved.</param>
    public void MarkSaved(FileFingerprint fingerprint, string savedText)
    {
        RefreshModified(() =>
        {
            _lastSavedFingerprint = fingerprint;
            AcceptedDiskFingerprint = null;
            _lastSavedText = savedText;
        });
        LastError = null;
    }

    public void SetSaveError(string message) => LastError = message;

    /// <summary>Turns the document back into an untitled one, for a first Save As that failed.</summary>
    public void ClearFilePath()
    {
        _filePath = null;
        _documentKey = $"untitled:{SessionId:N}";
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(DocumentKey));
        OnPropertyChanged(nameof(IsUntitled));
    }

    public void SetFilePath(string path)
    {
        _filePath = Path.GetFullPath(path);
        _documentKey = DocumentManager.CanonicalizePath(_filePath);
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(DocumentKey));
        OnPropertyChanged(nameof(IsUntitled));
    }

    public void SetEncodingAndLineEnding(FileEncodingKind encoding, LineEndingKind lineEnding)
    {
        Encoding = encoding;
        LineEnding = lineEnding;
        OnPropertyChanged(nameof(Encoding));
        OnPropertyChanged(nameof(LineEnding));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TextDocument.TextChanged -= OnTextChanged;
    }

    private void OnTextChanged(object? sender, EventArgs e)
    {
        if (_suppressTextChange)
        {
            return;
        }

        var text = TextDocument.Text;
        RefreshModified(() => Volatile.Write(ref _text, text));
        LastError = null;
        OnPropertyChanged(nameof(Text));
        TextChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies <paramref name="update"/> and recomputes <see cref="IsModified"/> in one step.</summary>
    private void RefreshModified(Action update, bool forceModified = false)
    {
        bool changed;
        lock (_modifiedLock)
        {
            update();
            var modified = forceModified || !string.Equals(Text, _lastSavedText, StringComparison.Ordinal);
            changed = modified != _isModified;
            _isModified = modified;
        }

        if (changed)
        {
            OnPropertyChanged(nameof(IsModified));
        }
    }

    private void ReplaceBuffer(string text)
    {
        _suppressTextChange = true;
        try
        {
            TextDocument.Text = text;
            TextDocument.UndoStack.ClearAll();
            Volatile.Write(ref _text, text);
        }
        finally
        {
            _suppressTextChange = false;
        }
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

}

public sealed class DocumentViewState : INotifyPropertyChanged
{
    private int _caretOffset;
    private double _horizontalOffset;
    private double _verticalOffset;

    public DocumentViewState(DocumentSession document, Guid? sourceGroupId, Guid paneId)
    {
        ViewId = Guid.NewGuid();
        Document = document;
        SourceGroupId = sourceGroupId;
        PaneId = paneId;
    }

    public Guid ViewId { get; }

    public DocumentSession Document { get; }

    public Guid? SourceGroupId { get; set; }

    public Guid PaneId { get; set; }

    /// <summary>Position among the other views sharing this pane; drives tab display order. Lower sorts first.</summary>
    public int TabOrder { get; set; }

    public int CaretOffset
    {
        get => _caretOffset;
        set
        {
            if (_caretOffset == value)
            {
                return;
            }

            _caretOffset = value;
            OnPropertyChanged(nameof(CaretOffset));
        }
    }

    public double HorizontalOffset
    {
        get => _horizontalOffset;
        set
        {
            if (Math.Abs(_horizontalOffset - value) < 0.01)
            {
                return;
            }

            _horizontalOffset = value;
            OnPropertyChanged(nameof(HorizontalOffset));
        }
    }

    public double VerticalOffset
    {
        get => _verticalOffset;
        set
        {
            if (Math.Abs(_verticalOffset - value) < 0.01)
            {
                return;
            }

            _verticalOffset = value;
            OnPropertyChanged(nameof(VerticalOffset));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
