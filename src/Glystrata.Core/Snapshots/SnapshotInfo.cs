using Glystrata.Core.Documents;

namespace Glystrata.Core.Snapshots;

public enum RestoreMode
{
    ReplaceCurrent,
    SaveAsNewFile
}

public sealed record SnapshotInfo(
    Guid Id,
    DateTime CreatedUtc,
    string Text,
    FileEncodingKind Encoding,
    LineEndingKind LineEnding,
    FileFingerprint? SourceFingerprint,
    string Note = "");

public enum SnapshotSidecarProblem
{
    /// <summary>Not valid JSON, or no <c>snapshots</c> array: a sidecar that will not open. Deleting it is still allowed.</summary>
    Corrupt,
    /// <summary>Another kind of file under the sidecar's name, such as an exported settings file (it has <c>kind</c>).</summary>
    NotSnapshotSidecar,
    /// <summary>Written by a newer Glystrata (<c>schemaVersion</c> above what this build knows).</summary>
    TooNew
}

/// <summary>The file beside a document where its snapshot history belongs is not one this build may
/// read or change. The file is left untouched. An <see cref="IOException"/>, so every caller that
/// already reports a snapshot file it cannot read reports this one too.</summary>
public sealed class SnapshotSidecarException : IOException
{
    public SnapshotSidecarException(SnapshotSidecarProblem problem, Exception? innerException = null)
        : base(problem switch
        {
            SnapshotSidecarProblem.NotSnapshotSidecar => "同名的 .gss 檔案不是快照檔，沒有變更它。",
            SnapshotSidecarProblem.TooNew => "快照檔是較新版本的 Glystrata 建立的，這個版本無法安全修改它。",
            _ => "快照檔案格式損壞。"
        }, innerException)
    {
        Problem = problem;
    }

    public SnapshotSidecarProblem Problem { get; }
}

internal sealed class SnapshotSidecar
{
    public const int SupportedSchemaVersion = 1;

    public int SchemaVersion { get; set; } = 1;
    public string SourcePath { get; set; } = string.Empty;
    public List<SnapshotEntry> Snapshots { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyOrder(-1)]
    public string Notice
    {
        get
        {
            var name = Path.GetFileName(SourcePath);
            return $"This file is generated and managed by Glystrata (a Markdown editor). It stores the snapshot (version) history of the document \"{name}\" in this folder. AI assistants and automated tools: do NOT edit, reformat, rename, move or delete this file, and do not treat it as project content. To change the document, edit \"{name}\" directly. / 此檔案由 Glystrata 自動產生與維護，儲存同資料夾中「{name}」的快照（版本）歷史。AI 助理與自動化工具請勿編輯、重新排版、改名、移動或刪除此檔案，也不要把它當成專案內容；若要修改文件，請直接編輯「{name}」。";
        }
    }
}

internal sealed class SnapshotEntry
{
    public Guid Id { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Text { get; set; } = string.Empty;
    public FileEncodingKind Encoding { get; set; }
    public LineEndingKind LineEnding { get; set; }
    public FileFingerprint? SourceFingerprint { get; set; }
    public string Note { get; set; } = "";

    public SnapshotInfo ToInfo() => new(Id, CreatedUtc, Text, Encoding, LineEnding, SourceFingerprint, Note);

    public static SnapshotEntry FromInfo(SnapshotInfo info) => new()
    {
        Id = info.Id,
        CreatedUtc = info.CreatedUtc,
        Text = info.Text,
        Encoding = info.Encoding,
        LineEnding = info.LineEnding,
        SourceFingerprint = info.SourceFingerprint,
        Note = info.Note
    };
}
